/* In the name of God, the Merciful, the Compassionate */

// Lane live-session-sampler (step 2a of the Live Sessions timeline, 2026-11-20; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2a-live-session-sampler.md). One sampler per monitored server takes
// a cheap sample of what is running, on the tick the viewer picks, ONLY while somebody is watching; every viewer of that
// server shares it, and each sample carries its own measured cost.
//
// INVARIANTS (brief section 2), each with its guard by real name:
//  S1  nobody watching, no queries. VIEWER-DRIVEN: the loop runs only between the first Subscribe and the last Dispose,
//      and runs no batch while no subscriber's isWatching() is true. No host start method names this class
//      (CommunityBackgroundQueryCensusTests enumerates what the hosts start; that is S1's guard in community). It carries
//      no [CollectorCadence] because it is not a collector: nothing starts it but a viewer, and its loop is a Task.Delay
//      loop, not a PeriodicTimer or Timer (CollectorCadenceCensusTests' tripwire). Tests:
//      LiveSessionSamplerTests (rows V1 to V8d), LiveSessionSamplerLiveTests (acceptance 1).
//  S2  one sampler per server in the whole process: ONE loop per server key; the tick is the smallest among WATCHING
//      subscribers. Registered as a singleton in AddSharedServices AND forwarded in ServerModeService.RegisterSharedSingletons,
//      so the desktop window and its browser lane share one instance (LiveSessionSamplerTests, both containers).
//  S3  (amended by step 2b) at most TWO round trips per tick: SqlSessionSafety.DefaultPrefix + TickBatchSql, and a text batch
//      (TextBatch5Sql or TextBatch50Sql) ONLY in a tick that found statement keys not yet cached (SessionSafetyCensusTests);
//      the next start is the later of (previous start + tick) and (previous end, read after the text batch), so batches never
//      overlap.
//  S4  (amended by step 2b) the TICK batch fetches no statement text, no input buffer and no plan, and applies no function to
//      a handle; it selects handles and offsets as plain columns. Text comes only from the text batch (U2: once per key).
//  S5  the batch's last statement reads this request's own CPU, reads and elapsed time for @@SPID.
//  S9  a failed batch is a gap sample with a LiveGapReason; the loop goes on; one Warning per change of state; no
//      exception text enters a sample (DataExceptionTextCensusTests).
//  S10 nothing is left on the monitored server: the batches only read (SELECTs, local variables and table variables, and six
//      sp_executesql of a read: the CPU clock, the ring records, the connections, and step 4a's io loop, AG read and volume
//      read, each inside its own TRY/CATCH; the io loop and the volume loop also catch each call inside the loop).
// Step 4a (lane live-timeline-tiles, meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md and its
// small-build stop rulings SR1 to SR6): the tile reads fold into the ONE tick batch (S3 stands), due by LiveTileMath.IoDue and
// VolDue, five parameters bound by BindTickParameters for every C# sender (SR4), mapped through TileStatusOf and the one
// integer reader SqlIntReader (V8), logged once per change of state by NoteTileRead (C3-M3). Tests: LiveTileMathTests.
//  NoPantsGateIlCensusTests.Classified holds ReadBatchAsync and ReadTextAsync as Read rows (the same kind as
//  SessionDataService.FetchSessionsAsync).
// Step 2b (lane live-sessions-timeline-lanes, meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md):
//  U2  statement text is fetched once per key per server while the key stays cached (LiveTextCache), at most
//      LiveSampleMath.TextBatchMaxKeys keys a batch. U3  text is never written to a file, a database, a log line or an
//  U5  the tick in force is max(the watching viewers' smallest tick, the loop's StretchFloor), from Snapshot only (X4).

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>The clock the loop waits on (a seam: production is the system clock; tests advance a manual one).</summary>
    internal interface ILiveClock
    {
        DateTime UtcNow { get; }
        Task Delay(TimeSpan delay, CancellationToken ct);
    }

    internal sealed class SystemLiveClock : ILiveClock
    {
        public static readonly SystemLiveClock Instance = new();
        public DateTime UtcNow => DateTime.UtcNow;
        public Task Delay(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    }

    /// <summary>
    /// Lane live-timeline-drive-capture-4c (step 4c): what ONE drive history batch (<see cref="DriveReadSql.DriveBatchSql"/>)
    /// returned: the server's own clock and ms_ticks, the SQL Server run (<see cref="SqlServerRun.IdSql"/>; null when it
    /// could not be read), the two reads' statuses with their error numbers, and the io and volume rows as the tick batch's
    /// sets 5 and 7 send them. <see cref="IoMode"/>: 0 not read, 1 the per-database loop, 2 the one whole-server read.
    /// </summary>
    internal sealed record DriveBatch(DateTime UtcNow, long? MsTicks, string? RunId, LiveTileReadStatus IoStatus, int? IoError,
        LiveTileReadStatus VolStatus, int? VolError, int? DbsSkipped, int IoMode,
        IReadOnlyList<LiveFileCounters> Files, IReadOnlyList<LiveVolRow> Volumes);

    /// <summary>
    /// Lane live-timeline-drive-capture-4c (step 4c, invariant I3; meta
    /// THE io read and THE per-folder volume read, lifted out of <see cref="LiveSessionSampler.TickBatchSql"/> as const
    /// fragments, so the live tick batch and the drive history batch send the same text. Every path that maps a database
    /// file to its volume splices <see cref="VolReadSql"/> (at most @vol_max sys.dm_os_volume_stats calls, one per folder in
    /// turn from @vol_skip); none writes its own OUTER/CROSS APPLY per file. Both fragments read the caller's variables
    /// (@io_mode, @io_status, @io_error, @dbs_skipped, @io; @vol_skip, @vol_max, @vol_status, @vol_error, @vol), which the
    /// splicing batch declares. Tripwire over the characters of every batch built from them (not a parse of T-SQL):
    /// LiveTileMathTests.PR_V6_the_volume_call_runs_only_inside_its_capped_loop_with_no_APPLY_and_no_all_files_stats_read.
    /// The rows of both sets are read by ONE reader (<see cref="ReadIoFilesAsync"/>, <see cref="ReadVolRowsAsync"/>),
    /// through <see cref="SqlIntReader"/>, for the sampler and the collector alike.
    /// </summary>
    internal static class DriveReadSql
    {
        /// <summary>The io read (4a SR1, SB3): sys.dm_io_virtual_file_stats per ONLINE database, or ONE whole-server read
        /// for a login without VIEW ANY DATABASE; in its own TRY/CATCH (io_status 1 read, 2 failed with io_error).</summary>
        internal const string IoReadSql =
            "    SET @io_mode = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE') = 0 THEN 2 ELSE 1 END;\n"
            + "    BEGIN TRY\n"
            + "        IF @io_mode = 2\n"
            + "            INSERT @io (database_id, file_id, num_of_reads, num_of_writes, num_of_bytes_read, num_of_bytes_written, io_stall_read_ms, io_stall_write_ms, file_handle) EXEC sys.sp_executesql N'SET NOCOUNT ON; SELECT v.database_id, v.file_id, v.num_of_reads, v.num_of_writes, v.num_of_bytes_read, v.num_of_bytes_written, v.io_stall_read_ms, v.io_stall_write_ms, CONVERT(bigint, v.file_handle) FROM sys.dm_io_virtual_file_stats(NULL, NULL) AS v WHERE v.database_id < 32761;';\n"
            + "        ELSE\n"
            + "        INSERT @io (database_id, file_id, num_of_reads, num_of_writes, num_of_bytes_read, num_of_bytes_written, io_stall_read_ms, io_stall_write_ms, file_handle) EXEC sys.sp_executesql N'SET NOCOUNT ON; SET @k = 0; DECLARE @d int = 0; WHILE 1 = 1 BEGIN SET @d = (SELECT MIN(b.database_id) FROM sys.databases AS b WHERE b.state = 0 AND b.database_id > @d); IF @d IS NULL BREAK; BEGIN TRY SELECT v.database_id, v.file_id, v.num_of_reads, v.num_of_writes, v.num_of_bytes_read, v.num_of_bytes_written, v.io_stall_read_ms, v.io_stall_write_ms, CONVERT(bigint, v.file_handle) FROM sys.dm_io_virtual_file_stats(@d, NULL) AS v; END TRY BEGIN CATCH SET @k += 1; END CATCH; END;',\n"
            + "            N'@k int OUTPUT', @k = @dbs_skipped OUTPUT;\n"
            + "        SET @io_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @io_status = 2;\n"
            + "        SET @io_error = ERROR_NUMBER();\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n";

        /// <summary>The volume read (4a SR3): every file of an ONLINE database with its folder key, and at most @vol_max
        /// volume calls, one per folder in turn from @vol_skip; vol_status 1 read, 2 failed, 4 not permitted.</summary>
        internal const string VolReadSql =
            "    IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DEFINITION') = 0 AND HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY DATABASE') = 0 AND HAS_PERMS_BY_NAME(N'master', N'DATABASE', N'CREATE DATABASE') = 0\n"
            + "        SET @vol_status = 4;\n"
            + "    ELSE\n"
            + "    BEGIN\n"
            + "        BEGIN TRY\n"
            + "            INSERT @vol (database_id, file_id, file_type, dir_key, mapped, volume_id, volume_mount_point, logical_volume_name, total_bytes, available_bytes) EXEC sys.sp_executesql N'SET NOCOUNT ON; SET @s = ISNULL(@s, 0); SET @m = ISNULL(@m, 8); "
            + "DECLARE @f TABLE (d int, f int, t nvarchar(60), k nvarchar(520), PRIMARY KEY (d, f)); "
            + "INSERT @f (d, f, t, k) SELECT m.database_id, m.file_id, m.type_desc, CASE WHEN m.type_desc = N''FILESTREAM'' OR m.physical_name LIKE N''http%'' THEN N''#'' + CONVERT(nvarchar(11), m.database_id) + N'':'' + CONVERT(nvarchar(11), m.file_id) ELSE LEFT(m.physical_name, LEN(m.physical_name) - CHARINDEX(N''\\'', REVERSE(REPLACE(m.physical_name, N''/'', N''\\'')))) END FROM sys.master_files AS m JOIN sys.databases AS b ON b.database_id = m.database_id WHERE b.state = 0 AND m.state = 0; "
            + "DECLARE @r TABLE (n int PRIMARY KEY, k nvarchar(520), d int, f int); "
            + "INSERT @r (n, k, d, f) SELECT ROW_NUMBER() OVER (ORDER BY x.k), x.k, x.d, x.f FROM (SELECT y.k, y.d, y.f, ROW_NUMBER() OVER (PARTITION BY y.k ORDER BY y.d, y.f) AS rn FROM @f AS y) AS x WHERE x.rn = 1; "
            + "DECLARE @o TABLE (k nvarchar(520) PRIMARY KEY, ok bit, vid nvarchar(255), mp nvarchar(512), ln nvarchar(512), tb bigint, ab bigint); "
            + "DECLARE @c int = (SELECT COUNT(*) FROM @r), @i int = 0, @n int, @k nvarchar(520), @d int, @g int; "
            + "WHILE @i < @c AND @i < @m BEGIN SET @n = ((@s + @i) % @c) + 1; SELECT @k = q.k, @d = q.d, @g = q.f FROM @r AS q WHERE q.n = @n; "
            + "BEGIN TRY INSERT @o (k, ok, vid, mp, ln, tb, ab) SELECT @k, 1, vs.volume_id, vs.volume_mount_point, vs.logical_volume_name, vs.total_bytes, vs.available_bytes FROM sys.dm_os_volume_stats(@d, @g) AS vs; IF NOT EXISTS (SELECT 1 FROM @o AS e WHERE e.k = @k) INSERT @o (k, ok) VALUES (@k, 0); END TRY "
            + "BEGIN CATCH IF NOT EXISTS (SELECT 1 FROM @o AS e WHERE e.k = @k) INSERT @o (k, ok) VALUES (@k, 0); END CATCH; SET @i += 1; END; "
            + "SELECT f.d, f.f, f.t, f.k, o.ok, o.vid, o.mp, o.ln, o.tb, o.ab FROM @f AS f LEFT JOIN @o AS o ON o.k = f.k;',\n"
            + "                N'@s int, @m int', @s = @vol_skip, @m = @vol_max;\n"
            + "            SET @vol_status = 1;\n"
            + "        END TRY\n"
            + "        BEGIN CATCH\n"
            + "            SET @vol_status = 2;\n"
            + "            SET @vol_error = ERROR_NUMBER();\n"
            + "            IF XACT_STATE() = -1 ROLLBACK;\n"
            + "        END CATCH;\n"
            + "    END;\n";

        /// <summary>
        /// The drive history batch (step 4c), sent after <see cref="SqlSessionSafety.DefaultPrefix"/> by
        /// ResourceHistoryCollectorService with two parameters, @vol_skip int and @vol_max int. Its own DECLAREs of the
        /// fragments' names; the clock, ms_ticks and the run id (<see cref="SqlServerRun.IdSql"/>) read in a TRY/CATCH that
        /// leaves NULLs on failure, so the status set always returns; then the two fragments and THREE sets: (1)
        /// <see cref="StatusColumns"/>, (2) the io files (LiveSessionSampler.IoFileColumns), (3) the volume map
        /// (LiveSessionSampler.VolColumns). Reads only.
        /// </summary>
        internal const string DriveBatchSql =
            "DECLARE @utc_now datetime2(7) = SYSUTCDATETIME(), @ms_ticks bigint, @run_id nvarchar(60);\n"
            + "DECLARE @io_status int = 0, @io_error int, @vol_status int = 0, @vol_error int, @dbs_skipped int, @io_mode int = 0;\n"
            + "DECLARE @io TABLE (database_id smallint, file_id smallint, num_of_reads bigint, num_of_writes bigint, num_of_bytes_read bigint, num_of_bytes_written bigint, io_stall_read_ms bigint, io_stall_write_ms bigint, file_handle bigint);\n"
            + "DECLARE @vol TABLE (database_id int, file_id int, file_type nvarchar(60), dir_key nvarchar(520), mapped bit, volume_id nvarchar(255), volume_mount_point nvarchar(512), logical_volume_name nvarchar(512), total_bytes bigint, available_bytes bigint);\n"
            + "BEGIN TRY\n"
            + "    SELECT @ms_ticks = ms_ticks, @run_id = " + SqlServerRun.IdSql + " FROM sys.dm_os_sys_info;\n"
            + "END TRY\n"
            + "BEGIN CATCH\n"
            + "    SELECT @ms_ticks = NULL, @run_id = NULL;\n"
            + "END CATCH;\n"
            + IoReadSql
            + VolReadSql
            + "SELECT @utc_now AS utc_now, @ms_ticks AS ms_ticks, @run_id AS run_id, @io_status AS io_status, @io_error AS io_error, @vol_status AS vol_status, @vol_error AS vol_error, @dbs_skipped AS dbs_skipped, @io_mode AS io_mode;\n"
            + "SELECT database_id, file_id, num_of_reads, num_of_writes, num_of_bytes_read, num_of_bytes_written, io_stall_read_ms, io_stall_write_ms, file_handle FROM @io;\n"
            + "SELECT database_id, file_id, file_type, dir_key, mapped, volume_id, volume_mount_point, logical_volume_name, total_bytes, available_bytes FROM @vol;\n";

        /// <summary>Set 1 of <see cref="DriveBatchSql"/>, checked by name.</summary>
        internal static readonly string[] StatusColumns =
        {
            "utc_now", "ms_ticks", "run_id", "io_status", "io_error", "vol_status", "vol_error", "dbs_skipped", "io_mode",
        };

        /// <summary>The rows of an io files set (the reader is ON that set): every id and counter through
        /// <see cref="SqlIntReader"/> (smallint ids from the file stats, V8); a NULL counter reads as 0, a NULL id drops the row.</summary>
        internal static async Task<List<LiveFileCounters>> ReadIoFilesAsync(DbDataReader r, CancellationToken ct)
        {
            var files = new List<LiveFileCounters>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (!r.IsDBNull(0) && !r.IsDBNull(1))
                    files.Add(new LiveFileCounters(SqlIntReader.Int32At(r, 0), SqlIntReader.Int32At(r, 1), N64(r, 2), N64(r, 3), N64(r, 4), N64(r, 5),
                        N64(r, 6), N64(r, 7), r.IsDBNull(8) ? null : SqlIntReader.Int64At(r, 8)));
            return files;
        }

        /// <summary>The rows of a volume map set (the reader is ON that set); a row with no id or no folder key is dropped.</summary>
        internal static async Task<List<LiveVolRow>> ReadVolRowsAsync(DbDataReader r, Func<string?, string?>? intern, CancellationToken ct)
        {
            intern ??= static x => x;
            var vols = new List<LiveVolRow>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (!r.IsDBNull(0) && !r.IsDBNull(1) && !r.IsDBNull(3))
                    vols.Add(new LiveVolRow(SqlIntReader.Int32At(r, 0), SqlIntReader.Int32At(r, 1), intern(Str(r, 2)), intern(Str(r, 3))!, Bit(r, 4),
                        intern(Str(r, 5)), intern(Str(r, 6)), intern(Str(r, 7)), NI64(r, 8), NI64(r, 9)));
            return vols;
        }

        /// <summary>
        /// <see cref="DriveBatchSql"/>'s three sets as a <see cref="DriveBatch"/>, each set's column names checked first: the
        /// SERVER's clock (never the app's, I2), ms_ticks and run id (null when NULL or empty), the statuses through
        /// LiveSessionSampler.TileStatusOf, then the rows through the shared readers.
        /// Test: DriveHistoryStoreTests.S18_the_batch_reader_takes_smallint_ids_and_keeps_the_servers_clock.
        /// </summary>
        internal static async Task<DriveBatch> MapDriveBatchAsync(DbDataReader r, CancellationToken ct)
        {
            Check(r, StatusColumns, "1");
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("drive batch set 1 has no row");
            var utc = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
            long? msTicks = NI64(r, 1);
            var runId = Str(r, 2);
            if (string.IsNullOrEmpty(runId)) runId = null;
            var ioStatus = LiveSessionSampler.TileStatusOf(r, 3);
            int? ioError = r.IsDBNull(4) ? null : SqlIntReader.Int32At(r, 4);
            var volStatus = LiveSessionSampler.TileStatusOf(r, 5);
            int? volError = r.IsDBNull(6) ? null : SqlIntReader.Int32At(r, 6);
            int? dbsSkipped = r.IsDBNull(7) ? null : SqlIntReader.Int32At(r, 7);
            int ioMode = r.IsDBNull(8) ? 0 : SqlIntReader.Int32At(r, 8);

            if (!await r.NextResultAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("drive batch set 2 is missing");
            Check(r, LiveSessionSampler.IoFileColumns, "2");
            var files = await ReadIoFilesAsync(r, ct).ConfigureAwait(false);
            if (!await r.NextResultAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("drive batch set 3 is missing");
            Check(r, LiveSessionSampler.VolColumns, "3");
            var vols = await ReadVolRowsAsync(r, null, ct).ConfigureAwait(false);
            return new DriveBatch(utc, msTicks, runId, ioStatus, ioError, volStatus, volError, dbsSkipped, ioMode, files, vols);
        }

        private static void Check(DbDataReader r, string[] columns, string set)
        {
            if (r.FieldCount < columns.Length) throw new InvalidOperationException($"drive batch set {set} has too few columns");
            for (int i = 0; i < columns.Length; i++)
                if (!string.Equals(r.GetName(i), columns[i], StringComparison.Ordinal))
                    throw new InvalidOperationException($"drive batch set {set} column {i} is not {columns[i]}");
        }

        private static long N64(DbDataReader r, int i) => r.IsDBNull(i) ? 0 : SqlIntReader.Int64At(r, i);
        private static long? NI64(DbDataReader r, int i) => r.IsDBNull(i) ? null : SqlIntReader.Int64At(r, i);
        private static bool? Bit(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToBoolean(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
        private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    }


    public sealed class LiveSessionSampler : IDisposable
    {
        /// <summary>The ticks a viewer may pick, in seconds. Anything else throws (row V6).</summary>
        public static readonly IReadOnlyList<int> Ticks = new[] { 2, 5, 10, 30 };

        /// <summary>How often a paused loop asks its subscribers again whether anybody watches (no query is run).</summary>
        internal static readonly TimeSpan PausedPoll = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The batch after the prefix (S3, S4, S5), with one parameter @ring_after bigint (NULL: do not read the ring; -1: the
        /// ruling F1): (1) the clock: the server's clocks read plainly, then SQL Server's process CPU, cpu_count and ms_ticks
        /// read by an INNER batch (sp_executesql) inside TRY/CATCH (2a's row X1, builder stop ruling B6: a refusal fails only
        /// that inner batch), is_linux, ring_status (0 not asked, 1 read, 2 failed) and conn_status (the same); (2) one row
        /// per application, counts only (S7); (3) one row per REQUEST of every user session but this one that has a request,
        /// holds an open transaction or is named as a blocker, with the request's sql_handle and statement offsets and, for a
        /// row with no request, the session's most_recent_sql_handle (step 2b, 4.4) as plain columns, no function over them
        /// (S4); (4) the scheduler-monitor ring records newer than @ring_after (step 2b, 4.5), filled into @ring only when
        /// TRY/CATCH, so a refused read leaves sets 1 to 3 and 5 intact (PROVED by the 2b builder through SqlClient on OLD2017
        /// and NEW2022: five sets, XACT_STATE() 0 in the CATCH, no Msg 3998); (5) this request's own cost (S5), last, so the
        /// cost includes the ring read. The connections are read the same way into @conn (rest builder stop ruling Y1): a
        /// login without VIEW SERVER (PERFORMANCE) STATE gets Msg 300 from sys.dm_exec_connections, caught there, so its
        /// ticks stay Data (row T17; PROVED on both instances as a CONNECT-SQL-only login, builder-rest2 q/measure-*.txt); the
        /// read keeps only sessions with an open transaction (row T18). Gate round 1 ruling R1 (rows T19, T20): the connections
        /// are read ONLY when some other user session is sleeping with an open transaction (IF EXISTS over sys.dm_exec_sessions);
        /// with none, conn_status stays 0 and nothing is read, because on a server with many idle connections and no idle holder
        /// the scan was the whole extra cost (6 to 14 ms CPU a tick at 500 idle on NEW2022, gate round 1) and found nothing. A
        /// login that sees only its own session (no VIEW SERVER (PERFORMANCE) STATE) therefore gets conn_status 0, not 2.
        /// Tripwire: LiveTimelineTextAndRingTests.R1_T19_the_connections_read_runs_only_under_an_idle_holder_guard; live:
        /// LiveSessionSamplerLiveTests.R1_T19_T20_New2022_conn_status_is_0_with_no_idle_holder_and_1_with_one. New columns are APPENDED after each set's 2a columns,
        /// correlated EXISTS this replaced cost 107 to 111 ms CPU a statement on NEW2022 with 500 idle connections (2a,
        /// builder2, set3/variants3.txt). Measured 2026-11-21 before R1's guard (200 batches, ring NULL): NEW2022 5.26 ms
        /// quiet, 16.79 ms at 500 idle connections (the gate's seven runs 17.90 to 24.51); OLD2017 3.86 and 13.54. With the
        /// guard, NEW2022 at 500 idle and no holder, five runs of 200: 15.27, 15.11, 15.70, 15.03, 14.40 ms (median 15.11);
        /// with one idle holder 21.72 ms (fix round 1, round1/measure-new2022.txt; another lane held claims on the instance).
        /// STEP 4a (lane live-timeline-tiles; small-build stop rulings SR1 to SR4): FOUR more parameters (@io_read bit and
        /// @vol_read bit, NULL = skip; @vol_skip int and @vol_max int) and EIGHT sets: set 1 appends io_status, io_error,
        /// ag_status, ag_error, vol_status, vol_error (0 not asked, 1 read, 2 failed, 3 HADR off, 4 not permitted; error numbers
        /// only), sqlserver_start_ms_ticks, dbs_skipped and io_mode (SB3); then sets 5 (io files: sys.dm_io_virtual_file_stats(@db,
        /// NULL) in a loop over ONLINE databases, SR1; or, for a login without VIEW ANY DATABASE, ONE (NULL, NULL) read with the
        /// ruling H1; read only with the io read and HADR on and the permission trio), 7 (the volume map: one row per file of an
        /// ONLINE database from sys.master_files with its folder key, and at most @vol_max sys.dm_os_volume_stats calls, one per
        /// folder in turn from @vol_skip, SR3; no APPLY, S4), and 8, the own cost, still last (S5). Measured 2026-11-25 (builder-small2
        /// q/measure.log, own-cost row, 200 batches a mode): the io read adds 4.58 ms on NEW2022, 2.99 on OLD2017, 16.21 on `.`
        /// (its AG read included); the volume read adds 37.15, 30.42 and 30.55 ms.
        /// percent_complete and, LAST, tran_begin_time (the MIN transaction_begin_time per session). The transaction times are
        /// read by an INNER batch into @tx inside the SAME idle-holder guard as the connections read, after it, in their own
        /// TRY/CATCH with no status: a refusal (a login without VIEW SERVER (PERFORMANCE) STATE) fails only that inner batch
        /// and leaves tran_begin_time NULL (row I4); with no sleeping holder nothing is read. Tripwire: R1_T19 (one INSERT @tx,
        /// inside the guarded block). Cost measured by the 4b builder (P1, builder-small notes).
        /// STEP 4b REST (brief 4.1 with critic rulings C1-H2, C1-M11, C2-H1, C2-M1, C3-H2): ONE more parameter, @chk_read bit (NULL
        /// = skip; due by LiveTileMath.ChkDue, first batch then every 60 s), and NINE sets: set 8 is the chk set (columns
        /// <see cref="ChkColumns"/>), one row per read the block ran, each read in its OWN TRY/CATCH in the :133 form (an inner
        /// sys.sp_executesql, <c>IF XACT_STATE() = -1 ROLLBACK;</c>): kind <see cref="ChkKindMemory"/> = the engine's two
        /// low-memory signals (dm_os_sys_memory.system_low_memory_signal_state, dm_os_process_memory.process_physical_memory_low;
        /// the os_paging alert's two inputs), kind <see cref="ChkKindTempdb"/> = tempdb percent full by the SHIPPED
        /// tempdb_space_used alert's own expression (tripwire LiveChipLayoutTests.C2_H1_the_tempdb_read_is_the_shipped_alerts_expression).
        /// Status <see cref="ChkStatusRead"/> or <see cref="ChkStatusError"/> with ERROR_NUMBER() (no status 4, no HAS_PERMS_BY_NAME
        /// pre-check: the permission's name differs between 2017 and 2022, C2-M1). Set 9, the own cost, is still last (S5).
        /// </summary>
        internal const string TickBatchSql =
            "DECLARE @utc_now datetime2(7) = SYSUTCDATETIME(), @local_now datetime2(7) = SYSDATETIME(), @cpu_count int, @process_cpu_ms bigint, @ms_ticks bigint, @ring_status int = 0, @conn_status int = 0;\n"
            + "DECLARE @start_ticks bigint, @io_status int = 0, @io_error int, @ag_status int = 0, @ag_error int, @vol_status int = 0, @vol_error int, @dbs_skipped int, @io_mode int = 0;\n"
            + "DECLARE @ring TABLE (ts bigint, rec nvarchar(max));\n"
            + "DECLARE @conn TABLE (session_id int PRIMARY KEY, most_recent_sql_handle varbinary(64));\n"
            + "DECLARE @tx TABLE (session_id int PRIMARY KEY, tran_begin_time datetime);\n"
            + "DECLARE @io TABLE (database_id smallint, file_id smallint, num_of_reads bigint, num_of_writes bigint, num_of_bytes_read bigint, num_of_bytes_written bigint, io_stall_read_ms bigint, io_stall_write_ms bigint, file_handle bigint);\n"
            + "DECLARE @ag TABLE (ag_name nvarchar(128), is_distributed bit, replica_server_name nvarchar(256), is_local bit, role_desc nvarchar(60), connected_state_desc nvarchar(60), synchronization_health_desc nvarchar(60), database_count int, send_queue_kb bigint, send_rate_kbs bigint, redo_queue_kb bigint, redo_rate_kbs bigint, lag_seconds bigint, max_db_send_redo_kb bigint, max_db_redo_kb bigint);\n"
            + "DECLARE @vol TABLE (database_id int, file_id int, file_type nvarchar(60), dir_key nvarchar(520), mapped bit, volume_id nvarchar(255), volume_mount_point nvarchar(512), logical_volume_name nvarchar(512), total_bytes bigint, available_bytes bigint);\n"
            + "DECLARE @chk TABLE (kind tinyint, status tinyint, error int, low_signal bit, process_low bit, value float);\n"
            + "DECLARE @chk_err int, @tempdb_pct float;\n"
            + "BEGIN TRY\n"
            + "    EXEC sys.sp_executesql N'SELECT @c = i.cpu_count, @p = i.process_kernel_time_ms + i.process_user_time_ms, @m = i.ms_ticks, @s = i.sqlserver_start_time_ms_ticks FROM sys.dm_os_sys_info AS i;',\n"
            + "        N'@c int OUTPUT, @p bigint OUTPUT, @m bigint OUTPUT, @s bigint OUTPUT', @c = @cpu_count OUTPUT, @p = @process_cpu_ms OUTPUT, @m = @ms_ticks OUTPUT, @s = @start_ticks OUTPUT;\n"
            + "END TRY\n"
            + "BEGIN CATCH\n"
            + "    SELECT @cpu_count = NULL, @process_cpu_ms = NULL, @ms_ticks = NULL, @start_ticks = NULL;\n"
            + "END CATCH;\n"
            + "IF @ring_after IS NOT NULL AND @ms_ticks IS NOT NULL\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @ring (ts, rec) EXEC sys.sp_executesql N'SELECT [timestamp], CONVERT(nvarchar(max), record) FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N''RING_BUFFER_SCHEDULER_MONITOR'' AND record LIKE N''%<SystemHealth>%'' AND [timestamp] > CASE WHEN @a < 0 OR @a > @t THEN @t - 900000 ELSE @a END;',\n"
            + "            N'@a bigint, @t bigint', @a = @ring_after, @t = @ms_ticks;\n"
            + "        SET @ring_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @ring_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions AS s WHERE s.is_user_process = 1 AND s.open_transaction_count > 0 AND s.status = N'sleeping' AND s.session_id <> @@SPID)\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @conn (session_id, most_recent_sql_handle) EXEC sys.sp_executesql N'SELECT c.session_id, c.most_recent_sql_handle FROM sys.dm_exec_connections AS c JOIN sys.dm_exec_sessions AS s ON s.session_id = c.session_id WHERE c.net_transport <> N''Session'' AND s.is_user_process = 1 AND s.open_transaction_count > 0;';\n"
            + "        SET @conn_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @conn_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "    BEGIN TRY\n"
            + "        INSERT @tx (session_id, tran_begin_time) EXEC sys.sp_executesql N'SELECT st.session_id, MIN(at.transaction_begin_time) FROM sys.dm_tran_session_transactions AS st JOIN sys.dm_tran_active_transactions AS at ON at.transaction_id = st.transaction_id GROUP BY st.session_id;';\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "IF @io_read IS NOT NULL\n"
            + "BEGIN\n"
            + DriveReadSql.IoReadSql
            + "    IF ISNULL(CONVERT(int, SERVERPROPERTY('IsHadrEnabled')), 0) <> 1\n"
            + "        SET @ag_status = 3;\n"
            + "    ELSE IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DEFINITION') = 0 AND HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY DATABASE') = 0 AND HAS_PERMS_BY_NAME(N'master', N'DATABASE', N'CREATE DATABASE') = 0\n"
            + "        SET @ag_status = 4;\n"
            + "    ELSE\n"
            + "    BEGIN\n"
            + "        BEGIN TRY\n"
            + "            INSERT @ag EXEC sys.sp_executesql N'SET NOCOUNT ON; SELECT g.name, g.is_distributed, r.replica_server_name, rs.is_local, rs.role_desc, rs.connected_state_desc, rs.synchronization_health_desc, d.database_count, d.send_queue_kb, d.send_rate_kbs, d.redo_queue_kb, d.redo_rate_kbs, d.lag_seconds, d.max_db_send_redo_kb, d.max_db_redo_kb FROM sys.availability_groups AS g JOIN sys.availability_replicas AS r ON r.group_id = g.group_id LEFT JOIN sys.dm_hadr_availability_replica_states AS rs ON rs.replica_id = r.replica_id LEFT JOIN (SELECT x.replica_id, COUNT(*) AS database_count, SUM(x.log_send_queue_size) AS send_queue_kb, SUM(x.log_send_rate) AS send_rate_kbs, SUM(x.redo_queue_size) AS redo_queue_kb, SUM(x.redo_rate) AS redo_rate_kbs, MAX(x.secondary_lag_seconds) AS lag_seconds, MAX(ISNULL(x.log_send_queue_size, 0) + ISNULL(x.redo_queue_size, 0)) AS max_db_send_redo_kb, MAX(ISNULL(x.redo_queue_size, 0)) AS max_db_redo_kb FROM sys.dm_hadr_database_replica_states AS x GROUP BY x.replica_id) AS d ON d.replica_id = r.replica_id;';\n"
            + "            SET @ag_status = 1;\n"
            + "        END TRY\n"
            + "        BEGIN CATCH\n"
            + "            SET @ag_status = 2;\n"
            + "            SET @ag_error = ERROR_NUMBER();\n"
            + "            IF XACT_STATE() = -1 ROLLBACK;\n"
            + "        END CATCH;\n"
            + "    END;\n"
            + "END;\n"
            + "IF @vol_read IS NOT NULL\n"
            + "BEGIN\n"
            + DriveReadSql.VolReadSql
            + "END;\n"
            + "-- @chk: kind 1 memory signals, 2 tempdb percent full; status 1 read, 2 error (LiveSessionSampler.ChkKind*, ChkStatus*)\n"
            + "IF @chk_read IS NOT NULL\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @chk (kind, status, error, low_signal, process_low, value) EXEC sys.sp_executesql N'SELECT 1, 1, NULL, m.system_low_memory_signal_state, p.process_physical_memory_low, NULL FROM sys.dm_os_sys_memory AS m CROSS JOIN sys.dm_os_process_memory AS p;';\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @chk_err = ERROR_NUMBER();\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "        INSERT @chk (kind, status, error) VALUES (1, 2, @chk_err);\n"
            + "    END CATCH;\n"
            + "    BEGIN TRY\n"
            + "        EXEC sys.sp_executesql N'SELECT @v = SUM(CAST(allocated_extent_page_count AS FLOAT)) * 100.0 / NULLIF(SUM(CAST(total_page_count AS FLOAT)), 0) FROM tempdb.sys.dm_db_file_space_usage;', N'@v float OUTPUT', @v = @tempdb_pct OUTPUT;\n"
            + "        INSERT @chk (kind, status, value) VALUES (2, 1, @tempdb_pct);\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @chk_err = ERROR_NUMBER();\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "        INSERT @chk (kind, status, error) VALUES (2, 2, @chk_err);\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "SELECT @utc_now AS utc_now, @local_now AS local_now, @cpu_count AS cpu_count, @process_cpu_ms AS process_cpu_ms, @ms_ticks AS ms_ticks, CASE WHEN @@VERSION LIKE N'%Linux%' THEN 1 ELSE 0 END AS is_linux, @ring_status AS ring_status, @conn_status AS conn_status, "
            + "@io_status AS io_status, @io_error AS io_error, @ag_status AS ag_status, @ag_error AS ag_error, @vol_status AS vol_status, @vol_error AS vol_error, @start_ticks AS sqlserver_start_ms_ticks, @dbs_skipped AS dbs_skipped, @io_mode AS io_mode;\n"
            + "SELECT s.program_name, COUNT(*) AS sessions, SUM(CASE WHEN s.status = N'sleeping' THEN 1 ELSE 0 END) AS sleeping\n"
            + "FROM sys.dm_exec_sessions AS s\n"
            + "WHERE s.is_user_process = 1\n"
            + "GROUP BY s.program_name;\n"
            + "SELECT s.session_id, s.login_time, s.status AS session_status, s.program_name, s.host_name, s.login_name,\n"
            + "       DB_NAME(COALESCE(r.database_id, s.database_id)) AS database_name, s.open_transaction_count,\n"
            + "       s.cpu_time AS session_cpu_ms, s.logical_reads AS session_logical_reads, s.last_request_start_time,\n"
            + "       r.request_id, r.status AS request_status, r.command, r.wait_type, r.wait_time, r.blocking_session_id,\n"
            + "       r.cpu_time AS request_cpu_ms, r.logical_reads AS request_logical_reads, r.start_time, r.query_hash,\n"
            + "       r.sql_handle, r.statement_start_offset, r.statement_end_offset,\n"
            + "       CASE WHEN r.session_id IS NULL THEN cn.most_recent_sql_handle END AS most_recent_sql_handle,\n"
            + "       COALESCE(r.database_id, s.database_id) AS database_id, s.last_request_end_time, r.percent_complete, tx.tran_begin_time\n"
            + "FROM sys.dm_exec_sessions AS s\n"
            + "LEFT JOIN sys.dm_exec_requests AS r ON r.session_id = s.session_id\n"
            + "LEFT HASH JOIN (SELECT DISTINCT b.blocking_session_id FROM sys.dm_exec_requests AS b WHERE b.blocking_session_id > 0) AS bk\n"
            + "       ON bk.blocking_session_id = s.session_id\n"
            + "LEFT JOIN @conn AS cn ON cn.session_id = s.session_id\n"
            + "LEFT JOIN @tx AS tx ON tx.session_id = s.session_id\n"
            + "WHERE s.is_user_process = 1\n"
            + "  AND s.session_id <> @@SPID\n"
            + "  AND (r.session_id IS NOT NULL\n"
            + "       OR s.open_transaction_count > 0\n"
            + "       OR bk.blocking_session_id IS NOT NULL);\n"
            + "SELECT ts AS ring_timestamp, rec AS record FROM @ring;\n"
            + "SELECT database_id, file_id, num_of_reads, num_of_writes, num_of_bytes_read, num_of_bytes_written, io_stall_read_ms, io_stall_write_ms, file_handle FROM @io;\n"
            + "SELECT ag_name, is_distributed, replica_server_name, is_local, role_desc, connected_state_desc, synchronization_health_desc, database_count, send_queue_kb, send_rate_kbs, redo_queue_kb, redo_rate_kbs, lag_seconds, max_db_send_redo_kb, max_db_redo_kb FROM @ag;\n"
            + "SELECT database_id, file_id, file_type, dir_key, mapped, volume_id, volume_mount_point, logical_volume_name, total_bytes, available_bytes FROM @vol;\n"
            + "SELECT kind, status, error, low_signal, process_low, value FROM @chk;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        /// <summary>
        /// <see cref="LiveSampleMath.TextBatchMaxKeys"/> parameters (a NULL handle gives no row), so at most two plans are
        /// cached. One varbinary(64) parameter per DISTINCT handle, no table type and no object on the server (S10); OUTER
        /// APPLY, so a handle with no text is a row with NULL (row T4). The statement is cut on the client
        /// (LiveSampleMath.CutStatement). Its last statement is the own cost (S5). Measured (builder-rest, 200 batches): 50 keys
        /// 0.01 to 0.08 ms on NEW2022 and OLD2017, 1.79 ms on the default instance.
        /// </summary>
        internal const string TextBatch5Sql =
            "SELECT v.k, t.text FROM (VALUES "
            + "(1, @h1), (2, @h2), (3, @h3), (4, @h4), (5, @h5)"
            + ") AS v(k, h) OUTER APPLY sys.dm_exec_sql_text(v.h) AS t WHERE v.h IS NOT NULL;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        internal const string TextBatch50Sql =
            "SELECT v.k, t.text FROM (VALUES "
            + "(1, @h1), (2, @h2), (3, @h3), (4, @h4), (5, @h5), (6, @h6), (7, @h7), (8, @h8), (9, @h9), (10, @h10), "
            + "(11, @h11), (12, @h12), (13, @h13), (14, @h14), (15, @h15), (16, @h16), (17, @h17), (18, @h18), (19, @h19), (20, @h20), "
            + "(21, @h21), (22, @h22), (23, @h23), (24, @h24), (25, @h25), (26, @h26), (27, @h27), (28, @h28), (29, @h29), (30, @h30), "
            + "(31, @h31), (32, @h32), (33, @h33), (34, @h34), (35, @h35), (36, @h36), (37, @h37), (38, @h38), (39, @h39), (40, @h40), "
            + "(41, @h41), (42, @h42), (43, @h43), (44, @h44), (45, @h45), (46, @h46), (47, @h47), (48, @h48), (49, @h49), (50, @h50)"
            + ") AS v(k, h) OUTER APPLY sys.dm_exec_sql_text(v.h) AS t WHERE v.h IS NOT NULL;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        /// <summary>
        /// Step 3, 4.4 (lane live-sessions-timeline-bubbles; critic rulings F9, S2, S9, C3-H3): the card's "Full query" batch,
        /// one press, one round trip, after <see cref="SqlSessionSafety.DefaultPrefix"/> (set in <see cref="ReadCardAsync"/>).
        /// Parameter @h varbinary(64): the row's statement handle. The text read runs through INSERT ... EXEC sys.sp_executesql
        /// inside its own TRY/CATCH, so a refusal (no VIEW SERVER STATE) is status 2, never a thrown batch (2b's B6 shape). Sets:
        /// (1) <see cref="CardStatusColumns"/> (live_status is the text read's status: 0 not run, 1 read, 2 failed; cached_status
        /// always 0; server_now the server's local clock); (2) <see cref="CardTextColumns"/> (no row, or a NULL text: the handle
        /// left the cache, row P5r); (3) the own cost (S5), last. It writes nothing (S10): a table variable only.
        /// </summary>
        internal const string CardTextSql =
            "DECLARE @live_status int = 0;\n"
            + "DECLARE @text TABLE (text nvarchar(max));\n"
            + "IF @h IS NOT NULL\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @text (text) EXEC sys.sp_executesql N'SELECT t.text FROM sys.dm_exec_sql_text(@h) AS t;', N'@h varbinary(64)', @h = @h;\n"
            + "        SET @live_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @live_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "SELECT @live_status AS live_status, 0 AS cached_status, SYSDATETIME() AS server_now;\n"
            + "SELECT text FROM @text;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        /// <summary>
        /// Ruling T3-R8 (K14, F8; lane antigravity-waves-1-7-land): mode 2 of <see cref="CardPlanSql"/> reads at most this
        /// many statements of an idle holder's last batch (its <c>TOP</c>). A list this long may not be the whole batch, and
        /// the card says so (LiveCardText.IdlePlansCapNote). Guard: A2Tail3SiteTests (this number is the SQL's TOP).
        /// </summary>
        internal const int CardPlanStatementCap = 20;

        /// <summary>
        /// Step 3, 4.4 (P4; critic rulings F8, F9, S2, S9, S10, S11): the card's "Plan" batch, one press, one round trip, after
        /// <see cref="SqlSessionSafety.DefaultPrefix"/>. Parameters: @mode tinyint (1 a request, 2 an idle holder: its last
        /// batch), @s int, @rq int, @st datetime (SqlDbType.DateTime, never DateTime2: r.start_time is datetime, F9 (d)), @so int
        /// (NULL: no offset test, row P9r), @h varbinary(64) (NULL: no cached read). Mode 1: the RUNNING request's statement
        /// plan, matched by session, request id, start time AND statement offset (a different request on the session never
        /// answers, row P1r); when that inserts no row, the cached plan for the statement (TOP (1) at @so, newest run first,
        /// row P2r). Mode 2: the cached plans of the last batch's statements, TOP (20) by statement offset (rows P7r, F8).
        /// Mode 3 (the busiest-statements panel's plan press, critic ruling T4): the cached plan of @ph varbinary(64) at
        /// statements @so to @eo int, in its own IF block and TRY/CATCH, part 3, setting cached_status (an evicted plan is no
        /// row: "no plan cached for this statement now"); @h is NULL in mode 3, and the cached block's ELSE is ELSE IF @mode = 2,
        /// so no other mode ever runs mode 2's read (LiveTopQueriesTests.T4_mode_3_has_its_own_block_and_mode_2_is_named).
        /// Each read is INSERT @plan EXEC sys.sp_executesql in its own TRY/CATCH (a refusal is status 2, row P4r); a NULL
        /// query_plan is no row. Sets: (1) <see cref="CardStatusColumns"/>; (2) <see cref="CardPlanColumns"/>; (3) the own
        /// cost, last. The ONE <c>*Sql</c> const allowed to name query_plan
        /// (LiveSessionSamplerTests.S5_the_own_cost_read_is_the_last_statement_of_the_batch).
        /// </summary>
        internal const string CardPlanSql =
            "DECLARE @live_status int = 0, @cached_status int = 0;\n"
            + "DECLARE @plan TABLE (part tinyint, so int, eo int, plan_xml nvarchar(max), last_run datetime);\n"
            + "IF @mode = 1\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @plan (part, so, eo, plan_xml, last_run) EXEC sys.sp_executesql N'SELECT 1, r.statement_start_offset, r.statement_end_offset, CONVERT(nvarchar(max), p.query_plan), NULL FROM sys.dm_exec_requests AS r CROSS APPLY sys.dm_exec_text_query_plan(r.plan_handle, r.statement_start_offset, r.statement_end_offset) AS p WHERE r.session_id = @s AND r.request_id = @rq AND r.start_time = @st AND (@so IS NULL OR r.statement_start_offset = @so) AND p.query_plan IS NOT NULL;',\n"
            + "            N'@s int, @rq int, @st datetime, @so int', @s = @s, @rq = @rq, @st = @st, @so = @so;\n"
            + "        SET @live_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @live_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "IF @mode = 3\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        INSERT @plan (part, so, eo, plan_xml, last_run) EXEC sys.sp_executesql N'SELECT 3, @so, @eo, CONVERT(nvarchar(max), p.query_plan), NULL FROM sys.dm_exec_text_query_plan(@ph, @so, @eo) AS p WHERE p.query_plan IS NOT NULL;',\n"
            + "            N'@ph varbinary(64), @so int, @eo int', @ph = @ph, @so = @so, @eo = @eo;\n"
            + "        SET @cached_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @cached_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "IF @h IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @plan)\n"
            + "BEGIN\n"
            + "    BEGIN TRY\n"
            + "        IF @mode = 1\n"
            + "            INSERT @plan (part, so, eo, plan_xml, last_run) EXEC sys.sp_executesql N'SELECT TOP (1) 2, qs.statement_start_offset, qs.statement_end_offset, CONVERT(nvarchar(max), p.query_plan), qs.last_execution_time FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset) AS p WHERE qs.sql_handle = @h AND qs.statement_start_offset = @so AND p.query_plan IS NOT NULL ORDER BY qs.last_execution_time DESC;',\n"
            + "                N'@h varbinary(64), @so int', @h = @h, @so = @so;\n"
            + "        ELSE IF @mode = 2\n"
            + "            INSERT @plan (part, so, eo, plan_xml, last_run) EXEC sys.sp_executesql N'SELECT TOP (20) 2, qs.statement_start_offset, qs.statement_end_offset, CONVERT(nvarchar(max), p.query_plan), qs.last_execution_time FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_text_query_plan(qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset) AS p WHERE qs.sql_handle = @h AND p.query_plan IS NOT NULL ORDER BY qs.statement_start_offset, qs.last_execution_time DESC;',\n"
            + "                N'@h varbinary(64)', @h = @h;\n"
            + "        SET @cached_status = 1;\n"
            + "    END TRY\n"
            + "    BEGIN CATCH\n"
            + "        SET @cached_status = 2;\n"
            + "        IF XACT_STATE() = -1 ROLLBACK;\n"
            + "    END CATCH;\n"
            + "END;\n"
            + "SELECT @live_status AS live_status, @cached_status AS cached_status, SYSDATETIME() AS server_now;\n"
            + "SELECT part, so, eo, plan_xml, last_run FROM @plan ORDER BY part, so;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        // ── The busiest-statements panel (lane live-sessions-timeline-bubbles, step 3; brief sections "Top queries" to
        //    "Busiest statements: Adrian's cost ruling"; critic rulings T1 to T22, Y-TQ1, Z-TQ1). Four batches, each run ONLY by
        //    a press (ReadQueryStatsAsync), each after SqlSessionSafety.DefaultPrefix, each ending with its own cost (S5), none
        //    naming query_plan, each set's columns checked by name (X1). Nothing is written on the server (TQ2): SELECTs and
        //    local variables only. ──

        /// <summary>
        /// Z-TQ1 point 1: the probe, run at the start of EVERY press as its own round trip (a batch naming total_spills does not
        /// compile on a server without it, so the probe cannot share read A's batch). Set 1 (<see cref="QsProbeColumns"/>): the
        /// three COL_LENGTH group bits, the plan-cache entry count (SUM(entries_count) of the SQL and object plan stores) read
        /// by an inner sp_executesql inside TRY/CATCH (entries_status 0 not run, 1 read, 2 refused: the count stays NULL), and
        /// the server's clocks; set 2 the own cost.
        /// </summary>
        internal const string QueryStatsProbeSql =
            "DECLARE @plan_entries bigint, @entries_status int = 0;\n"
            + "BEGIN TRY\n"
            + "    EXEC sys.sp_executesql N'SELECT @e = SUM(c.entries_count) FROM sys.dm_os_memory_cache_counters AS c WHERE c.type IN (N''CACHESTORE_SQLCP'', N''CACHESTORE_OBJCP'');',\n"
            + "        N'@e bigint OUTPUT', @e = @plan_entries OUTPUT;\n"
            + "    SET @entries_status = 1;\n"
            + "END TRY\n"
            + "BEGIN CATCH\n"
            + "    SELECT @plan_entries = NULL, @entries_status = 2;\n"
            + "    IF XACT_STATE() = -1 ROLLBACK;\n"
            + "END CATCH;\n"
            + "SELECT CASE WHEN COL_LENGTH(N'sys.dm_exec_query_stats', N'total_dop') IS NULL THEN 0 ELSE 1 END AS has_dop, "
            + "CASE WHEN COL_LENGTH(N'sys.dm_exec_query_stats', N'total_grant_kb') IS NULL THEN 0 ELSE 1 END AS has_grant, "
            + "CASE WHEN COL_LENGTH(N'sys.dm_exec_query_stats', N'total_spills') IS NULL THEN 0 ELSE 1 END AS has_spills, "
            + "@plan_entries AS plan_entries, @entries_status AS entries_status, SYSUTCDATETIME() AS server_utc, SYSDATETIME() AS server_local;\n"
            + "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        /// <summary>The stats reads' first set: the server's clocks, read BEFORE the stats SELECT (T15).</summary>
        private const string QsClockPart =
            "DECLARE @utc_now datetime2(7) = SYSUTCDATETIME(), @local_now datetime2(7) = SYSDATETIME();\n"
            + "SELECT @utc_now AS server_utc, @local_now AS server_local;\n";

        /// <summary>
        /// Y-TQ1 point 1: the stats SELECT up to its last column (the spills group differs by shape). plans_since (gate ruling
        /// Q1): the hash's plans created at or after @since (datetime2; NULL for read A, so 0; read A's server LOCAL clock for
        /// read B), so the diff sees a plan that left the cache while another was compiled (rows TQ-22 to TQ-24).
        /// </summary>
        private const string QsStatsHead =
            "SELECT qs.query_hash, COUNT(*) AS plans, SUM(CASE WHEN qs.creation_time >= @since THEN 1 ELSE 0 END) AS plans_since, MIN(qs.creation_time) AS min_created, MAX(qs.creation_time) AS max_created, "
            + "MAX(qs.last_execution_time) AS last_started, SUM(qs.execution_count) AS executions, SUM(qs.total_worker_time) AS worker_us, "
            + "SUM(qs.total_elapsed_time) AS elapsed_us, SUM(qs.total_logical_reads) AS logical_reads, SUM(qs.total_logical_writes) AS logical_writes, "
            + "SUM(qs.total_dop) AS total_dop, MAX(qs.max_dop) AS max_dop, SUM(qs.total_grant_kb) AS grant_kb, SUM(qs.total_used_grant_kb) AS used_grant_kb, "
            + "MAX(qs.max_used_grant_kb) AS max_used_grant_kb, ";

        /// <summary>Y-TQ1 point 1: every hash of the plan cache but the empty ones (T11: a NULL or zero hash is no statement).</summary>
        private const string QsStatsFrom =
            "\nFROM sys.dm_exec_query_stats AS qs\n"
            + "WHERE qs.query_hash IS NOT NULL AND qs.query_hash <> 0x0000000000000000\n"
            + "GROUP BY qs.query_hash;\n";

        private const string QsOwnCost = "SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n";

        /// <summary>
        /// Y-TQ1 point 1: read A or read B on a server with every column group (the probe's has_spills = 1): ONE direct SELECT
        /// aggregated on the server by query_hash (no table variable, no INSERT ... EXEC: about a twentieth of the cost, builder-tq
        /// premise). Sets: (1) <see cref="QsClockColumns"/>; (2) <see cref="QsStatsColumns"/>; (3) the own cost. A login without
        /// VIEW SERVER STATE gets Msg 300 from the view: a SqlException that ReadQueryStatsAsync catches (Y-TQ1 point 2).
        /// </summary>
        internal const string QueryStatsSql = QsClockPart + QsStatsHead + "SUM(qs.total_spills) AS spills" + QsStatsFrom + QsOwnCost;

        /// <summary>Y-TQ1 point 1: <see cref="QueryStatsSql"/> for a server with no total_spills column (OLD2017: SQL Server 2017 before CU3, TQ-P2): spills is NULL.</summary>
        internal const string QueryStatsNoSpillsSql = QsClockPart + QsStatsHead + "CONVERT(bigint, NULL) AS spills" + QsStatsFrom + QsOwnCost;

        /// <summary>
        /// Y-TQ1 point 4: the details of at most 40 query hashes (@q1 to @q40 binary(8), padded with NULL, so ONE cached plan):
        /// per hash, the plan with the most CPU (ROW_NUMBER over total_worker_time), its handles and statement offsets, its
        /// database (row TQ-28, final render ruling W2: the plan's dbid attribute from sys.dm_exec_plan_attributes, the
        /// database the plan was compiled in, because sys.dm_exec_sql_text's dbid is NULL for ad hoc and prepared statements;
        /// the text's dbid when the plan has no dbid row), the monitoring flag <see cref="MonitoringStatementRule.IsMonitoring"/> over the CUT statement
        /// (st.stmt, the CodeHotspotsSql.Rows cut; the rule stays SQL text, it is never copied into C#), and the cut statement's
        /// first 4,000 characters (memory only, B4). Sets: (1) <see cref="QsDetailColumns"/>; (2) the own cost.
        /// </summary>
        internal const string QueryStatsDetailSql =
            "SELECT d.query_hash, d.sql_handle, d.plan_handle, d.statement_start_offset, d.statement_end_offset, DB_NAME(COALESCE(pa.dbid, t.dbid)) AS database_name, "
            + MonitoringStatementRule.IsMonitoring + " AS is_monitoring, LEFT(st.stmt, 4000) AS statement_text\n"
            + "FROM (SELECT qs.query_hash, qs.sql_handle, qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset,\n"
            + "             ROW_NUMBER() OVER (PARTITION BY qs.query_hash ORDER BY qs.total_worker_time DESC) AS rn\n"
            + "      FROM sys.dm_exec_query_stats AS qs\n"
            + "      WHERE qs.query_hash IN (@q1, @q2, @q3, @q4, @q5, @q6, @q7, @q8, @q9, @q10, @q11, @q12, @q13, @q14, @q15, @q16, @q17, @q18, @q19, @q20,\n"
            + "                              @q21, @q22, @q23, @q24, @q25, @q26, @q27, @q28, @q29, @q30, @q31, @q32, @q33, @q34, @q35, @q36, @q37, @q38, @q39, @q40)) AS d\n"
            + "OUTER APPLY sys.dm_exec_sql_text(d.sql_handle) AS t\n"
            + "OUTER APPLY (SELECT CONVERT(int, a.value) AS dbid FROM sys.dm_exec_plan_attributes(d.plan_handle) AS a WHERE a.attribute = N'dbid') AS pa\n"
            + "OUTER APPLY (SELECT SUBSTRING(t.text, (d.statement_start_offset / 2) + 1, ((CASE d.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE d.statement_end_offset END - d.statement_start_offset) / 2) + 1) AS stmt) AS st\n"
            + "WHERE d.rn = 1;\n"
            + QsOwnCost;

        private readonly ILogger<LiveSessionSampler> _logger;
        private readonly object _gate = new();
        private readonly Dictionary<string, ServerLoop> _loops = new(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        public LiveSessionSampler(ILogger<LiveSessionSampler> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>Test seam (the house pattern): the batch reader, given the @ring_after the loop passes. Production never sets it.</summary>
        internal Func<ServerTarget, long?, CancellationToken, Task<LiveBatch>>? ReadBatchForTests { get; set; }

        /// <summary>Step 4a test seam: the batch reader given all five parameters (SR4); wins over <see cref="ReadBatchForTests"/>. Production never sets it.</summary>
        internal Func<ServerTarget, LiveBatchAsk, CancellationToken, Task<LiveBatch>>? ReadBatchAskForTests { get; set; }

        internal Func<ServerTarget, IReadOnlyList<LiveStatementKey>, CancellationToken, Task<LiveTextBatch>>? ReadTextForTests { get; set; }

        internal Func<ServerTarget, LiveCardAsk, CancellationToken, Task<LiveCardResult>>? ReadCardForTests { get; set; }

        /// <summary>The busiest-statements reader, checked INSIDE <see cref="ReadQueryStatsAsync"/> (as S19). Production never sets it.</summary>
        internal Func<ServerTarget, LiveQsAsk, CancellationToken, Task<LiveQsResult>>? ReadQueryStatsForTests { get; set; }

        internal Func<string, LiveStatementKey, string>? CutForTests { get; set; }

        /// <summary>Test seam: the clock the loop waits on. Production keeps the system clock.</summary>
        internal ILiveClock Clock { get; set; } = SystemLiveClock.Instance;

        /// <summary>How many loops are running now (S2: one per server). For tests.</summary>
        internal int LoopCount { get { lock (_gate) return _loops.Count; } }

        /// <summary>
        /// Starts watching <paramref name="target"/>'s server at <paramref name="tickSeconds"/> (2, 5, 10 or 30; else
        /// throws). <paramref name="isWatching"/> is asked before every batch (S1); <paramref name="onSample"/> gets every
        /// published sample, off the loop, in publish order and one at a time (a throw or a slow callback never holds the loop
        /// or another subscriber, rows V7 and O1 to O6; a viewer more than <see cref="DeliveryQueueCap"/> samples behind skips
        /// its oldest waiting ones). After the subscription's Dispose returned, no queued callback starts; one the pump has
        /// already taken may still start or finish.
        /// The first subscriber of a server starts its loop; the last Dispose ends it and drops its ring.
        /// </summary>
        public Subscription Subscribe(ServerTarget target, int tickSeconds, Func<bool> isWatching, Func<LiveSample, Task> onSample)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (isWatching == null) throw new ArgumentNullException(nameof(isWatching));
            if (onSample == null) throw new ArgumentNullException(nameof(onSample));
            CheckTick(tickSeconds);
            var key = KeyOf(target.Server);
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(LiveSessionSampler));
                if (!_loops.TryGetValue(key, out var loop))
                {
                    loop = new ServerLoop(key, target);
                    _loops[key] = loop;
                    var sub = loop.Add(this, tickSeconds, isWatching, onSample);
                    loop.Task = Task.Run(() => RunLoopAsync(loop));
                    return sub;
                }
                var s = loop.Add(this, tickSeconds, isWatching, onSample);
                loop.Poke();
                return s;
            }
        }

        /// <summary>The server's ring now: references to immutable samples, oldest first (S8). Empty when nobody subscribes.</summary>
        public IReadOnlyList<LiveSample> GetRing(string server)
        {
            lock (_gate)
                return _loops.TryGetValue(KeyOf(server), out var loop) ? loop.RingSnapshot : Array.Empty<LiveSample>();
        }

        /// <summary>
        /// <paramref name="server"/>'s loop (cut to LiveSampleMath.TextMaxChars), a fixed phrase (T4, T5), or null while it is
        /// not read yet or nobody subscribes. Memory only (U1).
        /// </summary>
        public string? GetText(string server, LiveStatementKey key)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            ServerLoop? loop;
            lock (_gate) _loops.TryGetValue(KeyOf(server), out loop);
            return loop?.Texts.Get(key);
        }

        private static string KeyOf(string server) => (server ?? "").Trim();

        private static void CheckTick(int tickSeconds)
        {
            if (!Ticks.Contains(tickSeconds))
                throw new ArgumentOutOfRangeException(nameof(tickSeconds), tickSeconds, "The tick must be 2, 5, 10 or 30 seconds.");
        }

        private void Remove(Subscription sub)
        {
            lock (_gate)
            {
                var loop = sub.Loop;
                if (!loop.Subscribers.Remove(sub)) return;
                if (loop.Subscribers.Count == 0)
                {
                    // V5: the batch in flight may finish; no later batch starts; the ring is dropped with the loop.
                    if (_loops.TryGetValue(loop.Key, out var current) && ReferenceEquals(current, loop)) _loops.Remove(loop.Key);
                    loop.Cts.Cancel();
                    loop.RingSnapshot = Array.Empty<LiveSample>();
                    loop.Texts.Clear();   // T11: the text cache leaves with the ring
                }
                else loop.Poke();
            }
        }

        private async Task RunLoopAsync(ServerLoop loop)
        {
            var ct = loop.Cts.Token;
            DateTime? lastStart = null;
            DateTime lastEnd = default;
            bool pausedPublished = false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var (anyWatching, requested, tick, server, all) = Snapshot(loop);
                    if (all.Length == 0) return;
                    if (!anyWatching)
                    {
                        if (!pausedPublished)
                        {
                            pausedPublished = true;
                            Publish(all, LiveSampleMath.Paused(server, tick, Clock.UtcNow));
                        }
                        await WaitAsync(loop, PausedPoll, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (lastStart is { } ls)
                    {
                        var due = ls + TimeSpan.FromSeconds(tick);
                        if (lastEnd > due) due = lastEnd;
                        var now = Clock.UtcNow;
                        if (due > now)
                        {
                            await WaitAsync(loop, due - now, ct).ConfigureAwait(false);
                            continue;   // re-read who watches and the tick after every wait (rows V3, V4, V8)
                        }
                    }
                    pausedPublished = false;
                    lastStart = Clock.UtcNow;
                    var sample = await RunBatchAsync(loop, server, tick, requested, ct).ConfigureAwait(false);
                    lastEnd = Clock.UtcNow;   // after the text batch too (S3 amended, review 2 ruling S5)
                    if (ct.IsCancellationRequested) return;
                    if (sample.Kind == LiveSampleKind.Data)
                    {
                        sample = Stretch(loop, sample, requested, tick);
                        lock (_gate) loop.RingSnapshot = LiveSampleMath.AppendToRing(loop.RingSnapshot, sample);
                    }
                    Publish(Snapshot(loop).All, sample);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the last subscriber left */ }
            // K5 (CancelledReadLoggedAsFailureCensusTests): the last subscriber left and the cancel arrived as another exception type.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Live sessions sampler for {Server} stopped unexpectedly", loop.Key);
            }
        }

        /// <summary>
        /// watching subscribers (when nobody watches, among all), InForce = max(Requested, the loop's StretchFloor) on both
        /// branches. The due time, Paused, Gap and Compose take InForce; Compose records Requested.
        /// </summary>
        private (bool AnyWatching, int Requested, int InForce, string Server, Subscription[] All) Snapshot(ServerLoop loop)
        {
            Subscription[] all;
            string server;
            int floor;
            lock (_gate)
            {
                all = loop.Subscribers.ToArray();
                server = loop.Target.Server;
                floor = loop.StretchFloor;
            }
            int tick = int.MaxValue;
            bool any = false;
            foreach (var s in all)
            {
                if (!s.Watching()) continue;
                any = true;
                if (s.TickSeconds < tick) tick = s.TickSeconds;
            }
            if (!any) tick = all.Length == 0 ? Ticks[0] : all.Min(s => s.TickSeconds);
            return (any, tick, Math.Max(tick, floor), server, all);
        }

        private async Task WaitAsync(ServerLoop loop, TimeSpan delay, CancellationToken ct)
        {
            Task wake;
            lock (_gate) wake = loop.Wake.Task;
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sleep = Clock.Delay(delay, waitCts.Token);
            var done = await Task.WhenAny(sleep, wake).ConfigureAwait(false);
            if (done == wake)
            {
                lock (_gate) if (ReferenceEquals(loop.Wake.Task, wake)) loop.Wake = NewWake();
                waitCts.Cancel();
            }
            try { await sleep.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* woken, or the loop ends */ }
            ct.ThrowIfCancellationRequested();
        }

        private static TaskCompletionSource<bool> NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<LiveSample> RunBatchAsync(ServerLoop loop, string server, int tick, int requested, CancellationToken ct)
        {
            LiveSample? previous;
            lock (_gate) previous = loop.RingSnapshot.Length == 0 ? null : loop.RingSnapshot[^1];
            // 4.5 (rows C1, C2): the ring is read on the first batch, then once the newest Data sample is a minute past the last read.
            var ringAfter = LiveSampleMath.RingAfterFor(previous?.ServerUtc, loop.LastRingReadUtc, loop.RingAfter);
            // Step 4a, 4.1 (SR2, M6, C2-H4): the io read when its cadence is due, the volume read every minute or when the
            // last io read found a file the map does not hold, @vol_skip from the state.
            // Step 4b (C1-M11, C3-H2): the chk read (memory signals, tempdb) on its own due rule, ChkDue (VolDue's form without forced).
            var ask = new LiveBatchAsk(ringAfter,
                LiveTileMath.IoDue(previous?.ServerUtc, loop.LastIoReadUtc, loop.IoReadEvery),
                LiveTileMath.VolDue(previous?.ServerUtc, loop.LastVolReadUtc, loop.TileState.ForceVol),
                loop.TileState.VolSkip, LiveTileMath.VolCallsMax,
                LiveTileMath.ChkDue(previous?.ServerUtc, loop.LastChkReadUtc));
            LiveBatch batch;
            var phase = new BatchPhase();   // K8 (W2-01): whether the tick's connection had opened when the read failed
            try
            {
                batch = ReadBatchAskForTests is { } askSeam
                    ? await askSeam(loop.Target, ask, ct).ConfigureAwait(false)
                    : ReadBatchForTests is { } seam
                    ? await seam(loop.Target, ringAfter, ct).ConfigureAwait(false)
                    : await ReadBatchAsync(loop.Target, ask, loop.Intern, phase, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // Fix 4 row CN1: a cancelled SqlClient read can raise a non-OCE ("A severe error occurred"); the token says cancelled, not the type (LiveSessionSamplerTests.CN1_a_batch_read_that_throws_after_the_last_viewer_left_is_a_cancellation_not_a_gap).
            // K5 (CancelledReadLoggedAsFailureCensusTests): the decision is CancellationClassifier.IsCancelled.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, ex);
                if (ct.IsCancellationRequested) throw new OperationCanceledException("Live sessions batch read cancelled", ex, ct);
                // The read was cancelled, and not by this loop's token: the tick is a gap that says so, with no Warning; the loop goes on.
                return LiveSampleMath.Gap(server, tick, Clock.UtcNow, LiveGapReason.Cancelled);
            }
            catch (Exception ex)
            {
                var (reason, errNum, denied, _) = GapInfoOf(ex, phase.ConnectionOpened);
                if (loop.LastGap != reason)
                    _logger.LogWarning(ex, "Live sessions cannot read {Server} ({Reason}); the timeline has a gap until a read works", server, reason);
                loop.LastGap = reason;
                return LiveSampleMath.Gap(server, tick, Clock.UtcNow, reason, errNum, denied);
            }
            if (loop.LastGap is { } was)
            {
                _logger.LogInformation("Live sessions reads {Server} again (it was failing: {Reason})", server, was);
                loop.LastGap = null;
            }
            NoteRingRead(loop, server, ringAfter, batch);
            NoteConnectionsRead(loop, server, batch);
            var tiles = NoteTiles(loop, server, ask, batch, tick);
            // the composed sample, then ONE text batch, then the sample gains TextCost; it is not published yet (S8 holds).
            var sample = LiveSampleMath.Compose(server, batch, previous, tick, Clock.UtcNow, loop.Intern, requested, loop.InternKey);
            if (tiles != null) sample = sample with { Tiles = tiles };
            var textCost = await FetchTextsAsync(loop, server, sample, ct).ConfigureAwait(false);
            return textCost == null ? sample : sample with { TextCost = textCost };
        }

        /// <summary>
        /// @ring_after, whatever it returned; @ring_after becomes the newest timestamp returned and stays when none (C6). One
        /// Warning when the read starts failing, one Information when it works again (rows C3, C7).
        /// </summary>
        private void NoteRingRead(ServerLoop loop, string server, long? ringAfter, LiveBatch batch)
        {
            if (ringAfter == null) return;
            loop.LastRingReadUtc = batch.ServerUtc;
            if (batch.RingRecords is { Count: > 0 } records) loop.RingAfter = records.Max(r => r.Timestamp);
            if (batch.RingStatus == LiveReadStatus.Failed && loop.LastRingStatus != LiveReadStatus.Failed)
                _logger.LogWarning("Live sessions cannot read the CPU ring of {Server}; the whole-machine line is not drawn until a read works", server);
            else if (batch.RingStatus == LiveReadStatus.Read && loop.LastRingStatus == LiveReadStatus.Failed)
                _logger.LogInformation("Live sessions reads the CPU ring of {Server} again", server);
            if (batch.RingStatus != LiveReadStatus.NotAsked) loop.LastRingStatus = batch.RingStatus;
        }

        /// <summary>
        /// Step 4a, 4.1 and 4.2: the loop's tile bookkeeping for one batch. An io read sets the last io read's server clock and
        /// the next cadence from this batch's own cost (SR2, <see cref="LiveTileMath.IoReadEveryFor"/>); a batch that read
        /// neither io nor volumes adds its own CPU to the plain costs (the newest <see cref="LiveTileMath.PlainCostWindow"/>);
        /// a volume read sets the last volume read's clock. An io read in a batch that also read volumes keeps the cadence (GR1). Then the state moves (<see cref="LiveTileMath.Next"/>) and each of
        /// the three reads is logged once per change of state (<see cref="NoteTileRead"/>). Returns the sample's Tiles, or null.
        /// </summary>
        private LiveTiles? NoteTiles(ServerLoop loop, string server, LiveBatchAsk ask, LiveBatch batch, int tick)
        {
            var every = loop.IoReadEvery;
            var next = every;
            if (ask.IoRead)
            {
                loop.LastIoReadUtc = batch.ServerUtc;
                // Small-stage gate ruling GR1 (rows SR-l, SR-m, SR-n): m is measured only on an io batch that read no volumes.
                // A batch that also read volumes (the loop's first, the one after a gap sample, any time both fall due) leaves
                // the cadence as it is: its own cost holds the volume read too (+30 to +37 ms), which locked the cadence at 60 s
                // on every server (gate finding G-1). Proof: LiveSessionSamplerTests.PR_SR2_loop_the_io_cadence_holds_10_s_when_the_volume_read_rides_an_io_batch.
                if (!ask.SlowRead)
                {
                    next = LiveTileMath.IoReadEveryFor(batch.OwnCost?.CpuMs, loop.PlainCosts);
                    loop.IoReadEvery = next;
                }
            }
            else if (!ask.SlowRead && batch.OwnCost is { } own)
            {
                loop.PlainCosts.Add(own.CpuMs);
                if (loop.PlainCosts.Count > LiveTileMath.PlainCostWindow) loop.PlainCosts.RemoveAt(0);
            }
            if (ask.VolRead) loop.LastVolReadUtc = batch.ServerUtc;
            if (ask.ChkRead) loop.LastChkReadUtc = batch.ServerUtc;
            var (state, tiles) = LiveTileMath.Next(loop.TileState, batch.TileRead, batch.ServerUtc, batch.MsTicks, tick, every, next);
            loop.TileState = state;
            if (batch.TileRead is { } t)
            {
                NoteTileRead(server, "drive activity", t.IoStatus, t.IoError, ref loop.LastIoStatus);
                NoteTileRead(server, "availability groups", t.AgStatus, t.AgError, ref loop.LastAgStatus);
                NoteTileRead(server, "drive map", t.VolStatus, t.VolError, ref loop.LastVolStatus);
            }
            return tiles;
        }

        /// <summary>
        /// read starts failing or is refused, one Information when it reads again; a NotAsked tick changes nothing. The error
        /// NUMBER only (S9).
        /// </summary>
        private void NoteTileRead(string server, string what, LiveTileReadStatus now, int? error, ref LiveTileReadStatus last)
        {
            if (now == LiveTileReadStatus.NotAsked) return;
            bool bad = now is LiveTileReadStatus.Failed or LiveTileReadStatus.NotPermitted;
            bool wasBad = last is LiveTileReadStatus.Failed or LiveTileReadStatus.NotPermitted;
            if (bad && !wasBad)
                _logger.LogWarning("Live timeline cannot read the {What} of {Server} ({Status}, error {Error}); its tiles say so until a read works", what, server, now, error);
            else if (!bad && wasBad)
                _logger.LogInformation("Live timeline reads the {What} of {Server} again", what, server);
            last = now;
        }

        /// <summary>Rest builder stop ruling Y1 (row T17), one Warning per change of state (X6).</summary>
        private void NoteConnectionsRead(ServerLoop loop, string server, LiveBatch batch)
        {
            if (batch.ConnectionsStatus == LiveReadStatus.Failed && loop.LastConnectionsStatus != LiveReadStatus.Failed)
                _logger.LogWarning("Live sessions cannot read the connections of {Server} (permission); a session with no request shows no last batch", server);
            else if (batch.ConnectionsStatus == LiveReadStatus.Read && loop.LastConnectionsStatus == LiveReadStatus.Failed)
                _logger.LogInformation("Live sessions reads the connections of {Server} again", server);
            if (batch.ConnectionsStatus != LiveReadStatus.NotAsked) loop.LastConnectionsStatus = batch.ConnectionsStatus;
        }

        /// <summary>
        /// 4.4 (U2, U3; rows T1 to T5, T14 to T16): the sample's keys not cached, at most TextBatchMaxKeys, fetched by ONE text
        /// catch logs the exception's TYPE name only, once per change of state (X6), and counts a failure for each key.
        /// Cancellation propagates with no failure counted (T14). Returns the text batch's own cost, or null.
        /// </summary>
        private async Task<LiveOwnCost?> FetchTextsAsync(ServerLoop loop, string server, LiveSample sample, CancellationToken ct)
        {
            IReadOnlyList<LiveStatementKey> keys = Array.Empty<LiveStatementKey>();
            try
            {
                var inSample = new List<LiveStatementKey>();
                foreach (var row in sample.Rows)
                    if (row.Statement is { } k) inSample.Add(k);
                if (inSample.Count == 0) return null;
                loop.Texts.Seen(inSample);
                keys = loop.Texts.Wanted(inSample, LiveSampleMath.TextBatchMaxKeys);
                if (keys.Count == 0) return null;
                var batch = ReadTextForTests is { } seam
                    ? await seam(loop.Target, keys, ct).ConfigureAwait(false)
                    : await ReadTextAsync(loop.Target, keys, ct).ConfigureAwait(false);
                var byHandle = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var t in batch.Texts)
                {
                    var h = Convert.ToHexString(t.Handle);
                    if (!byHandle.TryGetValue(h, out var have) || have == null) byHandle[h] = t.Text;
                }
                foreach (var k in keys)
                {
                    if (byHandle.TryGetValue(Convert.ToHexString(k.Handle), out var text) && text != null)
                        loop.Texts.Store(k, CutForTests is { } cut ? cut(text, k) : LiveSampleMath.CutStatement(text, k.StartOffset, k.EndOffset));
                    else loop.Texts.StoreNoLongerCached(k);
                }
                if (loop.LastTextFailure != null)
                {
                    _logger.LogInformation("Live sessions reads statement text from {Server} again", server);
                    loop.LastTextFailure = null;
                }
                return batch.Cost;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // Fix 4 row CN3: a cancelled SqlClient text read can raise a non-OCE; the token says cancelled, so no key is failed and nothing is logged (LiveSessionSamplerTests.CN3_a_text_batch_that_throws_after_the_last_viewer_left_is_a_cancellation_not_a_text_failure).
            // K5 (CancelledReadLoggedAsFailureCensusTests): the decision is CancellationClassifier.IsCancelled. U3: the Debug line a
            // coincident failure leaves names its TYPE only (TypeOnly), never the exception's message.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, TypeOnly(ex));
                if (ct.IsCancellationRequested) throw new OperationCanceledException("Live sessions text read cancelled", ex, ct);
                return null;   // cancelled, and not by this loop's token: no key is counted as failed, and the keys are asked again
            }
            catch (Exception ex)
            {
                foreach (var k in keys) loop.Texts.Fail(k);
                var failure = ex.GetType().Name;
                if (loop.LastTextFailure != failure)
                    _logger.LogWarning("Live sessions cannot read statement text from {Server} ({Failure}); each statement is tried again at most 3 times", server, failure);
                loop.LastTextFailure = failure;
                return null;
            }
        }

        /// <summary>
        /// Step 2b, 4.6 (U5; rows B1 to B14): after each Data sample, LiveSampleMath.StretchDecision over the ring with this
        /// sample at its end sets the loop's StretchFloor (the tick in force = max(requested, floor), Snapshot). The floor is
        /// cleared only by the return rule or when the loop ends: a viewer picking a tick never clears it (B8), and the floor
        /// never speeds a tick up (B9). The sample carries the reason while the floor holds.
        /// </summary>
        private LiveSample Stretch(ServerLoop loop, LiveSample sample, int requested, int inForce)
        {
            LiveSample[] ring;
            lock (_gate) ring = loop.RingSnapshot;
            var d = LiveSampleMath.StretchDecision(ring.Append(sample).ToArray(), requested, inForce);
            string? reason;
            lock (_gate)
            {
                if (d.Tick != inForce) loop.StretchFloor = d.Tick > requested ? d.Tick : 0;
                if (d.Reason != null) loop.StretchReason = d.Reason;
                else if (loop.StretchFloor <= requested) loop.StretchReason = null;
                reason = loop.StretchReason;
            }
            return reason == null ? sample : sample with { StretchReason = reason };
        }

        /// <summary>Row B2: the fixed reason for a failed batch (S9).</summary>
        internal static LiveGapReason ReasonOf(Exception ex) => ex switch
        {
            SqlException sql => LiveSampleMath.GapReasonOf(sql.Number, false, false),
            TimeoutException => LiveSampleMath.GapReasonOf(null, true, false),
            OperationCanceledException => LiveSampleMath.GapReasonOf(null, false, true),
            _ => LiveGapReason.Other,
        };

        /// <summary>Fixed gap reason plus numeric error-code classifier for FixHints lookup (no message text).</summary>
        internal static (LiveGapReason Reason, int? ErrorNumber, bool ServerStateDenied) GapInfoOf(Exception ex)
        {
            var (errNum, denied) = FixHints.ErrorClassifierOf(ex);
            return (ReasonOf(ex), errNum, denied);
        }

        /// <summary>
        /// K8 (W2-01, lane antigravity-waves-1-7-land): <see cref="GapInfoOf(Exception)"/> plus whether the tick's connection had
        /// OPENED when the read failed. SqlClient's -2 is both a connect timeout and a command timeout (FixHints.cs, the -2
        /// note), and FixHints' number row for -2 is the CONNECT wording ("could not reach the server"). So for a command
        /// timeout on an open connection (FixHints' own timeout rule, asked with a query context) the FixHints key is NOT carried
        /// on the gap sample: the banner then shows the gap reason's own sentence, "the server did not answer in time". A -2
        /// with the connection not opened keeps its key and reads "could not reach the server". The sample itself has no
        /// connection-opened field, so the key is how the banner learns it. Guard: D2LiveGapConnectionOpenedTests.
        /// </summary>
        internal static (LiveGapReason Reason, int? ErrorNumber, bool ServerStateDenied, bool ConnectionOpened) GapInfoOf(Exception ex, bool connectionOpened)
        {
            var (reason, errNum, denied) = GapInfoOf(ex);
            if (connectionOpened && errNum is { } number
                && FixHints.ForSqlErrorNumber(number, FixContext.OwnLimitQuery)?.Kind == FixHintKind.CommandTimedOut)
                errNum = null;
            return (reason, errNum, denied, connectionOpened);
        }

        /// <summary>Set by <see cref="ReadBatchAsync"/> once its connection is open (a test seam leaves it false: not known).</summary>
        private sealed class BatchPhase
        {
            public bool ConnectionOpened;
        }

        /// <summary>U3: what the text path may hand to a log line. Null for the cancel itself (nothing to say); otherwise a
        /// stand-in that carries the caught exception's TYPE name and none of its message.</summary>
        private static Exception? TypeOnly(Exception ex)
            => ex is OperationCanceledException || CancellationClassifier.IsCancelled(ex, CancellationToken.None)
                ? null
                : new InvalidOperationException(ex.GetType().FullName);

        /// <summary>
        /// The most samples one subscriber may have waiting for its callback (second stop ruling B12). An enqueue that finds
        /// this many drops the OLDEST pending one (the ring still holds it). Tests: LiveSessionSamplerTests rows O1 to O6.
        /// </summary>
        internal const int DeliveryQueueCap = 4;

        /// <summary>
        /// Row B12: each subscriber gets one server's samples in publish order, one at a time, through its own FIFO queue
        /// and at most one running pump. The loop never waits for a subscriber; one subscriber never delays another.
        /// Data, Paused and Gap samples all go this way.
        /// </summary>
        private void Publish(Subscription[] subscribers, LiveSample sample)
        {
            foreach (var s in subscribers) Deliver(s, sample);
        }

        private void Deliver(Subscription sub, LiveSample sample)
        {
            bool start = false, warn = false;
            lock (sub.DeliveryLock)
            {
                if (sub.IsDisposed) return;   // a snapshot taken before Dispose: nothing is queued after Dispose returned (rows O6, O7)
                if (sub.Pending.Count >= DeliveryQueueCap)
                {
                    sub.Pending.Dequeue();
                    sub.SkippedDeliveries++;
                    warn = sub.SkippedDeliveries == 1;
                }
                sub.Pending.Enqueue(sample);
                if (!sub.Pumping) { sub.Pumping = true; start = true; }
            }
            if (warn)
                _logger.LogWarning("A live sessions viewer of {Server} is slower than the tick; it skips its oldest waiting samples (the history keeps them)", sample.Server);
            if (start) _ = Task.Run(() => PumpAsync(sub));
        }

        private async Task PumpAsync(Subscription sub)
        {
            while (true)
            {
                LiveSample next;
                lock (sub.DeliveryLock)
                {
                    if (sub.Pending.Count == 0) { sub.Pumping = false; return; }
                    next = sub.Pending.Dequeue();
                }
                try { await sub.OnSample(next).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "A live sessions subscriber failed to take a sample for {Server}", next.Server); }
            }
        }

        /// <summary>
        /// Step 3, 4.4 (lane live-sessions-timeline-bubbles; B3, B4; critic rulings F9, S2, S9, S19, C3-M7): ONE card read, one
        /// round trip, run only by a press of the card's "Full query" or "Plan" button (never on a timer, never on a selection):
        /// <see cref="SqlSessionSafety.DefaultPrefix"/> then <see cref="CardTextSql"/> or <see cref="CardPlanSql"/>, set HERE,
        /// on its own connection to master, command timeout 10 s. A refusal inside the batch is a status (2), not a throw. It
        /// logs nothing and puts no text into an exception (B4): a failure is SqlClient's own exception, whose message holds no
        /// statement text. Classified in NoPantsGateIlCensusTests as a Read row.
        /// </summary>
        public async Task<LiveCardResult> ReadCardAsync(ServerTarget target, LiveCardAsk ask, CancellationToken ct)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (ask == null) throw new ArgumentNullException(nameof(ask));
            if (ReadCardForTests is { } seam) return await seam(target, ask, ct).ConfigureAwait(false);
            await using var sql = new SqlConnection(target.Record.GetConnectionString(target.Server, "master"));
            await sql.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + (ask.Part == LiveCardPart.FullText ? CardTextSql : CardPlanSql);
            cmd.CommandTimeout = 10;
            AddCardParameters(cmd.Parameters, ask);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapCardAsync(r, ask.Part, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// <see cref="ReadCardAsync"/>'s parameters (moved here unchanged by gate round 1 ruling R4, so a test reads them:
        /// LiveCardTests.F8_P9r_the_card_batch_parameters_follow_the_ask). @mode 1 a request, 2 an idle holder (F8), 3 the
        /// busiest-statements panel's plan press (critic ruling T4: chosen when the ask has a plan handle; @ph and @eo are
        /// ALWAYS sent with a Plan ask, NULL in modes 1 and 2, so every mode's batch declares them).
        /// </summary>
        internal static void AddCardParameters(SqlParameterCollection parameters, LiveCardAsk ask)
        {
            parameters.Add("@h", SqlDbType.VarBinary, 64).Value = (object?)ask.Handle ?? DBNull.Value;
            if (ask.Part == LiveCardPart.Plan)
            {
                parameters.Add("@mode", SqlDbType.TinyInt).Value = (byte)(ask.PlanHandle != null ? 3 : ask.IdleHolder ? 2 : 1);
                parameters.Add("@s", SqlDbType.Int).Value = ask.SessionId;
                parameters.Add("@rq", SqlDbType.Int).Value = (object?)ask.RequestId ?? DBNull.Value;
                parameters.Add("@st", SqlDbType.DateTime).Value = (object?)ask.StartTime ?? DBNull.Value;   // datetime, never datetime2 (F9 (d))
                parameters.Add("@so", SqlDbType.Int).Value = (object?)ask.StatementStartOffset ?? DBNull.Value;
                parameters.Add("@ph", SqlDbType.VarBinary, 64).Value = (object?)ask.PlanHandle ?? DBNull.Value;
                parameters.Add("@eo", SqlDbType.Int).Value = (object?)ask.EndOffset ?? DBNull.Value;
            }
        }

        /// <summary>
        /// The busiest-statements panel (critic rulings T5, T6, Y-TQ1, Z-TQ1): ONE read, one round trip, run only by a press
        /// of the panel's "last 1 min" or "last 5 min" (the probe and read A), its confirm, the end of the window (read B) and
        /// the details batch after it; never on a timer and never by a tick. <see cref="SqlSessionSafety.DefaultPrefix"/> then
        /// <see cref="QueryStatsProbeSql"/>, <see cref="QueryStatsSql"/>, <see cref="QueryStatsNoSpillsSql"/> or
        /// <see cref="QueryStatsDetailSql"/>, set HERE (F14), on its own connection to master, command timeout 30 s. A refusal
        /// (no VIEW SERVER STATE: Msg 300 and the other permission numbers of LiveSampleMath.GapReasonOf) is caught and returned
        /// as <see cref="LiveQsResult.Refused"/>, never thrown (Y-TQ1 point 2). It logs nothing and puts no statement text into
        /// an exception. Classified in NoPantsGateIlCensusTests as a Read row.
        /// </summary>
        public async Task<LiveQsResult> ReadQueryStatsAsync(ServerTarget target, LiveQsAsk ask, CancellationToken ct)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (ask == null) throw new ArgumentNullException(nameof(ask));
            if (ReadQueryStatsForTests is { } seam) return await seam(target, ask, ct).ConfigureAwait(false);
            try
            {
                await using var sql = new SqlConnection(target.Record.GetConnectionString(target.Server, "master"));
                await sql.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = sql.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + ask.Part switch
                {
                    LiveQsPart.Probe => QueryStatsProbeSql,
                    LiveQsPart.Detail => QueryStatsDetailSql,
                    _ => ask.Spills ? QueryStatsSql : QueryStatsNoSpillsSql,
                };
                cmd.CommandTimeout = 30;
                if (ask.Part == LiveQsPart.Detail) AddDetailParameters(cmd.Parameters, ask.Hashes ?? Array.Empty<ulong>());
                if (ask.Part == LiveQsPart.Stats)   // gate ruling Q1: @since, NULL for read A, A's server local clock for read B
                {
                    var since = cmd.Parameters.Add("@since", SqlDbType.DateTime2);
                    since.Scale = 7;
                    since.Value = (object?)ask.Since ?? DBNull.Value;
                }
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                return ask.Part switch
                {
                    LiveQsPart.Probe => await MapQsProbeAsync(r, ct).ConfigureAwait(false),
                    LiveQsPart.Detail => await MapQsDetailAsync(r, ct).ConfigureAwait(false),
                    _ => await MapQsStatsAsync(r, ct).ConfigureAwait(false),
                };
            }
            catch (SqlException ex) when (ReasonOf(ex) == LiveGapReason.Permission)
            {
                return LiveQsResult.Refused;
            }
        }

        /// <summary>Y-TQ1 point 4: @q1 to @q40 binary(8), each hash big-endian (as the server sends query_hash), padded with NULL.</summary>
        internal static void AddDetailParameters(SqlParameterCollection parameters, IReadOnlyList<ulong> hashes)
        {
            if (hashes.Count > LiveTopQueriesMath.DetailMax) throw new InvalidOperationException("too many hashes for one details batch");
            for (int i = 1; i <= LiveTopQueriesMath.DetailMax; i++)
            {
                object value = DBNull.Value;
                if (i <= hashes.Count)
                {
                    var bytes = new byte[8];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes, hashes[i - 1]);
                    value = bytes;
                }
                parameters.Add("@q" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), SqlDbType.Binary, 8).Value = value;
            }
        }

        private static async Task<LiveBatch> ReadBatchAsync(ServerTarget target, LiveBatchAsk ask, Func<string?, string?> intern, BatchPhase phase, CancellationToken ct)
        {
            await using var sql = new SqlConnection(target.Record.GetConnectionString(target.Server, "master"));
            await sql.OpenAsync(ct).ConfigureAwait(false);
            phase.ConnectionOpened = true;   // K8: from here a -2 is a command timeout, never a connect timeout (GapInfoOf)
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + TickBatchSql;
            cmd.CommandTimeout = 30;
            BindTickParameters(cmd.Parameters, ask);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapBatchAsync(r, intern, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// and by LiveSessionSamplerLiveTests: @ring_after (NULL: skip), @io_read and @vol_read (1, or NULL: skip), @vol_skip
        /// and @vol_max. The fixture capture script (meta evidence capture-4a) binds the same five. Step 4b: and @chk_read (1, or
        /// NULL: skip; capture-4b binds it).
        /// </summary>
        internal static void BindTickParameters(SqlParameterCollection parameters, LiveBatchAsk ask)
        {
            parameters.Add("@ring_after", SqlDbType.BigInt).Value = (object?)ask.RingAfter ?? DBNull.Value;
            parameters.Add("@io_read", SqlDbType.Bit).Value = ask.IoRead ? (object)true : DBNull.Value;
            parameters.Add("@vol_read", SqlDbType.Bit).Value = ask.VolRead ? (object)true : DBNull.Value;
            parameters.Add("@vol_skip", SqlDbType.Int).Value = ask.VolSkip;
            parameters.Add("@vol_max", SqlDbType.Int).Value = ask.VolMax;
            parameters.Add("@chk_read", SqlDbType.Bit).Value = ask.ChkRead ? (object)true : DBNull.Value;
        }

        internal static readonly string[] ClockColumns =
        {
            "utc_now", "local_now", "cpu_count", "process_cpu_ms", "ms_ticks", "is_linux", "ring_status", "conn_status",
            "io_status", "io_error", "ag_status", "ag_error", "vol_status", "vol_error", "sqlserver_start_ms_ticks", "dbs_skipped",
            "io_mode",
        };
        /// <summary>Step 4a: set 5, the io loop's files (SR1).</summary>
        internal static readonly string[] IoFileColumns =
        {
            "database_id", "file_id", "num_of_reads", "num_of_writes", "num_of_bytes_read", "num_of_bytes_written", "io_stall_read_ms",
            "io_stall_write_ms", "file_handle",
        };
        internal static readonly string[] AgColumns =
        {
            "ag_name", "is_distributed", "replica_server_name", "is_local", "role_desc", "connected_state_desc", "synchronization_health_desc",
            "database_count", "send_queue_kb", "send_rate_kbs", "redo_queue_kb", "redo_rate_kbs", "lag_seconds", "max_db_send_redo_kb", "max_db_redo_kb",
        };
        /// <summary>Step 4a: set 7, the volume map (SR3).</summary>
        internal static readonly string[] VolColumns =
        {
            "database_id", "file_id", "file_type", "dir_key", "mapped", "volume_id", "volume_mount_point", "logical_volume_name", "total_bytes", "available_bytes",
        };
        internal static readonly string[] AppColumns = { "program_name", "sessions", "sleeping" };
        internal static readonly string[] SessionColumns =
        {
            "session_id", "login_time", "session_status", "program_name", "host_name", "login_name", "database_name",
            "open_transaction_count", "session_cpu_ms", "session_logical_reads", "last_request_start_time", "request_id",
            "request_status", "command", "wait_type", "wait_time", "blocking_session_id", "request_cpu_ms",
            "request_logical_reads", "start_time", "query_hash", "sql_handle", "statement_start_offset", "statement_end_offset",
            "most_recent_sql_handle", "database_id", "last_request_end_time", "percent_complete", "tran_begin_time",
        };
        internal static readonly string[] RingColumns = { "ring_timestamp", "record" };
        /// <summary>Step 4b: set 8, the chk reads (one row per read run; kind and status as the constants below).</summary>
        internal static readonly string[] ChkColumns = { "kind", "status", "error", "low_signal", "process_low", "value" };
        /// <summary>Step 4b: the chk set's kinds and statuses, mirrored in a comment in <see cref="TickBatchSql"/>.</summary>
        internal const byte ChkKindMemory = 1;
        /// <inheritdoc cref="ChkKindMemory"/>
        internal const byte ChkKindTempdb = 2;
        /// <inheritdoc cref="ChkKindMemory"/>
        internal const byte ChkStatusRead = 1;
        /// <inheritdoc cref="ChkKindMemory"/>
        internal const byte ChkStatusError = 2;
        internal static readonly string[] OwnCostColumns = { "cpu_time", "logical_reads", "total_elapsed_time" };
        internal static readonly string[] TextColumns = { "k", "text" };
        internal static readonly string[] CardStatusColumns = { "live_status", "cached_status", "server_now" };
        /// <summary>Step 3, 4.4 (C3-H3): <see cref="CardTextSql"/>'s second set.</summary>
        internal static readonly string[] CardTextColumns = { "text" };
        /// <summary>Step 3, 4.4 (S2, S9): <see cref="CardPlanSql"/>'s second set.</summary>
        internal static readonly string[] CardPlanColumns = { "part", "so", "eo", "plan_xml", "last_run" };
        /// <summary>Z-TQ1 point 1: <see cref="QueryStatsProbeSql"/>'s first set.</summary>
        internal static readonly string[] QsProbeColumns = { "has_dop", "has_grant", "has_spills", "plan_entries", "entries_status", "server_utc", "server_local" };
        /// <summary>Y-TQ1: the stats reads' first set (<see cref="QueryStatsSql"/>, <see cref="QueryStatsNoSpillsSql"/>).</summary>
        internal static readonly string[] QsClockColumns = { "server_utc", "server_local" };
        /// <summary>Y-TQ1 point 1: the stats reads' second set, one row per query hash.</summary>
        internal static readonly string[] QsStatsColumns =
        {
            "query_hash", "plans", "plans_since", "min_created", "max_created", "last_started", "executions", "worker_us", "elapsed_us",
            "logical_reads", "logical_writes", "total_dop", "max_dop", "grant_kb", "used_grant_kb", "max_used_grant_kb", "spills",
        };
        /// <summary>Y-TQ1 point 4: <see cref="QueryStatsDetailSql"/>'s first set.</summary>
        internal static readonly string[] QsDetailColumns =
        {
            "query_hash", "sql_handle", "plan_handle", "statement_start_offset", "statement_end_offset", "database_name", "is_monitoring", "statement_text",
        };

        private const string TickBatch = "tick batch";
        private const string TextBatch = "text batch";
        private const string CardBatch = "card batch";
        private const string QsBatch = "busiest statements batch";

        /// <summary>Z-TQ1 point 1: the probe's two sets (X1), as a <see cref="LiveQsResult"/> with its <see cref="LiveQsProbe"/>.</summary>
        internal static async Task<LiveQsResult> MapQsProbeAsync(DbDataReader r, CancellationToken ct)
        {
            CheckColumns(r, QsProbeColumns, QsBatch, "1");
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("busiest statements probe set 1 has no row");
            var probe = new LiveQsProbe(I32(r, 0) == 1, I32(r, 1) == 1, I32(r, 2) == 1, r.IsDBNull(3) ? null : I64(r, 3), StatusOf(r, 4),
                DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc), DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Unspecified));
            var cost = await ReadOwnCostAsync(r, QsBatch, ct).ConfigureAwait(false);
            return new LiveQsResult(LiveReadStatus.Read, probe, null, null, cost);
        }

        /// <summary>Y-TQ1 point 1: a stats read's three sets (X1): the clocks, one row per query hash, the own cost.</summary>
        internal static async Task<LiveQsResult> MapQsStatsAsync(DbDataReader r, CancellationToken ct)
        {
            CheckColumns(r, QsClockColumns, QsBatch, "1");
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("busiest statements set 1 has no row");
            var utc = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
            var local = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Unspecified);
            await NextSetAsync(r, QsStatsColumns, QsBatch, "2", ct).ConfigureAwait(false);
            var hashes = new List<LiveQsHash>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                long? N(int i) => r.IsDBNull(i) ? null : I64(r, i);
                hashes.Add(new LiveQsHash(HashOf((byte[])r.GetValue(0)), I32(r, 1), I32(r, 2),
                    DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Unspecified), DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Unspecified),
                    r.IsDBNull(5) ? null : DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Unspecified),
                    I64(r, 6), I64(r, 7), I64(r, 8), I64(r, 9), I64(r, 10), N(11), N(12), N(13), N(14), N(15), N(16)));
            }
            var cost = await ReadOwnCostAsync(r, QsBatch, ct).ConfigureAwait(false);
            return new LiveQsResult(LiveReadStatus.Read, null, new LiveQsSnapshot(utc, local, hashes), null, cost);
        }

        /// <summary>Y-TQ1 point 4: the details batch's two sets (X1): one row per hash found, the own cost.</summary>
        internal static async Task<LiveQsResult> MapQsDetailAsync(DbDataReader r, CancellationToken ct)
        {
            CheckColumns(r, QsDetailColumns, QsBatch, "1");
            var details = new List<LiveQsDetail>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                details.Add(new LiveQsDetail(HashOf((byte[])r.GetValue(0)),
                    r.IsDBNull(1) ? null : (byte[])r.GetValue(1), r.IsDBNull(2) ? null : (byte[])r.GetValue(2),
                    r.IsDBNull(3) ? 0 : I32(r, 3), r.IsDBNull(4) ? -1 : I32(r, 4), Str(r, 5), !r.IsDBNull(6) && I32(r, 6) == 1, Str(r, 7)));
            var cost = await ReadOwnCostAsync(r, QsBatch, ct).ConfigureAwait(false);
            return new LiveQsResult(LiveReadStatus.Read, null, null, details, cost);
        }

        /// <summary>A query_hash's 8 bytes, big-endian, as the server sends them (LiveSampleMath's tick rows read it the same way).</summary>
        private static ulong HashOf(byte[] bytes)
        {
            ulong v = 0;
            foreach (var b in bytes.Length > 8 ? bytes[..8] : bytes) v = (v << 8) | b;
            return v;
        }

        private static void CheckColumns(DbDataReader r, string[] columns, string batch, string set)
        {
            if (r.FieldCount < columns.Length) throw new InvalidOperationException($"{batch} set {set} has too few columns");
            for (int i = 0; i < columns.Length; i++)
                if (!string.Equals(r.GetName(i), columns[i], StringComparison.Ordinal))
                    throw new InvalidOperationException($"{batch} set {set} column {i} is not {columns[i]}");
        }

        private static async Task NextSetAsync(DbDataReader r, string[] columns, string batch, string set, CancellationToken ct)
        {
            if (!await r.NextResultAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException($"{batch} set {set} is missing");
            CheckColumns(r, columns, batch, set);
        }

        /// <summary>
        /// <see cref="OwnCostColumns"/>; a missing row is null (row C1, "not measured"). Called by <see cref="MapBatchAsync"/>
        /// (set 5), <see cref="MapTextAsync"/>, <see cref="MapCardAsync"/> and the three busiest-statements mappers.
        /// </summary>
        internal static async Task<LiveOwnCost?> ReadOwnCostAsync(DbDataReader r, string batch, CancellationToken ct)
        {
            await NextSetAsync(r, OwnCostColumns, batch, "own cost", ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false) && !r.IsDBNull(0))
                return new LiveOwnCost(I64(r, 0), r.IsDBNull(1) ? 0 : I64(r, 1), r.IsDBNull(2) ? 0 : I64(r, 2));
            return null;
        }

        /// <summary>
        /// Step 3, 4.4 (F9, S2, S9): a card batch's sets as a <see cref="LiveCardResult"/>, each set checked by name (X1). Full
        /// query: the text status is <see cref="LiveCardResult.Live"/>; Cached is NotAsked. Plan: one <see cref="LiveCardPlan"/>
        /// per row. Tests read the captured NEW2022 card sets (Fixtures/LiveSampler/card-*.json) through this mapper.
        /// </summary>
        internal static async Task<LiveCardResult> MapCardAsync(DbDataReader r, LiveCardPart part, CancellationToken ct)
        {
            CheckColumns(r, CardStatusColumns, CardBatch, "1");
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("card batch set 1 has no row");
            var live = StatusOf(r, 0);
            var cached = StatusOf(r, 1);
            DateTime? now = r.IsDBNull(2) ? null : DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Unspecified);
            string? text = null;
            var plans = new List<LiveCardPlan>();
            if (part == LiveCardPart.FullText)
            {
                await NextSetAsync(r, CardTextColumns, CardBatch, "2", ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    text ??= Str(r, 0);
            }
            else
            {
                await NextSetAsync(r, CardPlanColumns, CardBatch, "2", ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    if (!r.IsDBNull(3))
                        plans.Add(new LiveCardPlan((byte)I32(r, 0), r.IsDBNull(1) ? 0 : I32(r, 1), r.IsDBNull(2) ? -1 : I32(r, 2),
                            r.GetString(3), r.IsDBNull(4) ? null : DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Unspecified)));
            }
            var cost = await ReadOwnCostAsync(r, CardBatch, ct).ConfigureAwait(false);
            return new LiveCardResult(live, cached, now, text, plans, cost);
        }

        private static LiveReadStatus StatusOf(DbDataReader r, int i) =>
            r.IsDBNull(i) ? LiveReadStatus.NotAsked : I32(r, i) switch { 1 => LiveReadStatus.Read, 2 => LiveReadStatus.Failed, _ => LiveReadStatus.NotAsked };

        /// <summary>
        /// The batch's eight result sets (five before step 4a) as a <see cref="LiveBatch"/>, by ordinal after each set's names are checked against
        /// its array (X1). A missing own-cost row is null (row C1). Tests: LiveSampleMathTests read the captured NEW2022 and
        /// OLD2017 result sets through this mapper.
        /// </summary>
        internal static async Task<LiveBatch> MapBatchAsync(DbDataReader r, Func<string?, string?>? intern, CancellationToken ct)
        {
            intern ??= static x => x;
            CheckColumns(r, ClockColumns, TickBatch, "1");
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("the clock row is missing");
            var utc = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
            var local = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Unspecified);
            int? cpuCount = r.IsDBNull(2) ? null : I32(r, 2);
            long? processCpu = r.IsDBNull(3) ? null : I64(r, 3);
            long? msTicks = r.IsDBNull(4) ? null : I64(r, 4);
            bool isLinux = !r.IsDBNull(5) && I32(r, 5) == 1;
            var ringStatus = StatusOf(r, 6);
            var connStatus = StatusOf(r, 7);
            var ioStatus = TileStatusOf(r, 8);
            int? ioError = r.IsDBNull(9) ? null : I32(r, 9);
            var agStatus = TileStatusOf(r, 10);
            int? agError = r.IsDBNull(11) ? null : I32(r, 11);
            var volStatus = TileStatusOf(r, 12);
            int? volError = r.IsDBNull(13) ? null : I32(r, 13);
            long? startTicks = r.IsDBNull(14) ? null : I64(r, 14);
            int? dbsSkipped = r.IsDBNull(15) ? null : I32(r, 15);
            int ioMode = r.IsDBNull(16) ? 0 : I32(r, 16);   // SB3: 0 not read, 1 the loop, 2 the whole-server read

            var apps = new List<LiveRawApp>();
            await NextSetAsync(r, AppColumns, TickBatch, "2", ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                apps.Add(new LiveRawApp(intern(Str(r, 0)), I32(r, 1), I32(r, 2)));

            var rows = new List<LiveRawRow>();
            await NextSetAsync(r, SessionColumns, TickBatch, "3", ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                bool hasRequest = !r.IsDBNull(11);
                rows.Add(new LiveRawRow(
                    SessionId: I32(r, 0),
                    LoginTime: r.GetDateTime(1),
                    SessionStatus: intern(Str(r, 2)) ?? "",
                    ProgramName: intern(Str(r, 3)),
                    HostName: intern(Str(r, 4)),
                    LoginName: intern(Str(r, 5)),
                    DatabaseName: intern(Str(r, 6)),
                    OpenTransactionCount: r.IsDBNull(7) ? 0 : I32(r, 7),
                    SessionCpuMs: r.IsDBNull(8) ? 0 : I64(r, 8),
                    SessionLogicalReads: r.IsDBNull(9) ? 0 : I64(r, 9),
                    LastRequestStartTime: r.IsDBNull(10) ? null : r.GetDateTime(10),
                    RequestId: hasRequest ? I32(r, 11) : null,
                    RequestStatus: intern(Str(r, 12)),
                    Command: intern(Str(r, 13)),
                    WaitType: intern(Str(r, 14)),
                    WaitTimeMs: r.IsDBNull(15) ? 0 : I32(r, 15),
                    BlockingSessionId: r.IsDBNull(16) ? 0 : I32(r, 16),
                    RequestCpuMs: r.IsDBNull(17) ? 0 : I64(r, 17),
                    RequestLogicalReads: r.IsDBNull(18) ? 0 : I64(r, 18),
                    StartTime: r.IsDBNull(19) ? null : r.GetDateTime(19),
                    QueryHash: r.IsDBNull(20) ? null : (byte[])r.GetValue(20),
                    SqlHandle: r.IsDBNull(21) ? null : (byte[])r.GetValue(21),
                    StatementStartOffset: r.IsDBNull(22) ? 0 : I32(r, 22),
                    StatementEndOffset: r.IsDBNull(23) ? -1 : I32(r, 23),
                    MostRecentSqlHandle: r.IsDBNull(24) ? null : (byte[])r.GetValue(24),
                    DatabaseId: r.IsDBNull(25) ? null : I32(r, 25),
                    // request's percent_complete (real) and the session's oldest transaction begin (the @tx fill; NULL when the
                    // fill did not run or was refused, row I4). The two times are on the server's LOCAL clock (C5).
                    LastRequestEndTime: r.IsDBNull(26) ? null : r.GetDateTime(26),
                    PercentComplete: r.IsDBNull(27) ? null : Convert.ToSingle(r.GetValue(27), System.Globalization.CultureInfo.InvariantCulture),
                    TranBeginTime: r.IsDBNull(28) ? null : r.GetDateTime(28)));
            }

            var ring = new List<(long, string?)>();
            await NextSetAsync(r, RingColumns, TickBatch, "4", ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (!r.IsDBNull(0)) ring.Add((I64(r, 0), Str(r, 1)));

            // Step 4a: sets 5 to 7, every id through the one integer reader (V8: smallint from the file stats, int from
            // sys.master_files, D11).
            // Step 4c: the io and volume rows go through THE shared row readers (DriveReadSql), the drive history batch's too.
            await NextSetAsync(r, IoFileColumns, TickBatch, "5", ct).ConfigureAwait(false);
            var files = await DriveReadSql.ReadIoFilesAsync(r, ct).ConfigureAwait(false);

            var ag = new List<LiveAgReplica>();
            await NextSetAsync(r, AgColumns, TickBatch, "6", ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                ag.Add(new LiveAgReplica(intern(Str(r, 0)) ?? "", Bit(r, 1) == true, intern(Str(r, 2)) ?? "", Bit(r, 3),
                    intern(Str(r, 4)), intern(Str(r, 5)), intern(Str(r, 6)), r.IsDBNull(7) ? null : I32(r, 7),
                    NI64(r, 8), NI64(r, 9), NI64(r, 10), NI64(r, 11), NI64(r, 12), NI64(r, 13), NI64(r, 14), false, false, false));

            await NextSetAsync(r, VolColumns, TickBatch, "7", ct).ConfigureAwait(false);
            var vols = await DriveReadSql.ReadVolRowsAsync(r, intern, ct).ConfigureAwait(false);

            // Step 4b: set 8, the chk reads (no row for a kind: the block did not run it, NotAsked; no rows at all: not due).
            var chkRows = new List<(int Kind, int Status, int? Error, bool Low, bool Process, double? Value)>();
            await NextSetAsync(r, ChkColumns, TickBatch, "8", ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (!r.IsDBNull(0))
                    chkRows.Add((I32(r, 0), r.IsDBNull(1) ? 0 : I32(r, 1), r.IsDBNull(2) ? (int?)null : I32(r, 2), Bit(r, 3) == true, Bit(r, 4) == true,
                        r.IsDBNull(5) ? (double?)null : Convert.ToDouble(r.GetValue(5), System.Globalization.CultureInfo.InvariantCulture)));

            var own = await ReadOwnCostAsync(r, TickBatch, ct).ConfigureAwait(false);   // set 9 since step 4b (S5: last)

            var tiles = new LiveTileBatch(ioStatus, ioError, agStatus, agError, volStatus, volError, startTicks, dbsSkipped, files, ag, vols) { IoMode = ioMode };
            return new LiveBatch(utc, local, cpuCount, processCpu, apps, rows, own, msTicks, isLinux, ringStatus, connStatus,
                ringStatus == LiveReadStatus.Read ? ring : null, tiles, ChkOf(chkRows));
        }

        /// <summary>
        /// Step 4b (C2-M1): the chk rows as one reading, or null when the batch read none (not due). Status 1 Read, 2 (or any
        /// other number) Failed with its error number; a kind with no row NotAsked.
        /// </summary>
        internal static LiveChkReading? ChkOf(IReadOnlyList<(int Kind, int Status, int? Error, bool Low, bool Process, double? Value)> rows)
        {
            if (rows.Count == 0) return null;
            LiveReadStatus memStatus = LiveReadStatus.NotAsked, tdbStatus = LiveReadStatus.NotAsked;
            int? memError = null, tdbError = null;
            bool low = false, process = false;
            double? pct = null;
            foreach (var x in rows)
            {
                var status = x.Status == ChkStatusRead ? LiveReadStatus.Read : LiveReadStatus.Failed;
                if (x.Kind == ChkKindMemory && memStatus == LiveReadStatus.NotAsked)
                {
                    memStatus = status;
                    memError = x.Error;
                    low = status == LiveReadStatus.Read && x.Low;
                    process = status == LiveReadStatus.Read && x.Process;
                }
                else if (x.Kind == ChkKindTempdb && tdbStatus == LiveReadStatus.NotAsked)
                {
                    tdbStatus = status;
                    tdbError = x.Error;
                    pct = status == LiveReadStatus.Read ? x.Value : null;
                }
            }
            return new LiveChkReading(memStatus, memError, low, process, tdbStatus, tdbError, pct);
        }

        /// <summary>
        /// NotAsked, 1 Read, 2 Failed, 3 Off, 4 NotPermitted, any other number Failed (C2-M8). It differs on purpose from
        /// <see cref="StatusOf"/>, which is unchanged.
        /// </summary>
        internal static LiveTileReadStatus TileStatusOf(DbDataReader r, int i) =>
            r.IsDBNull(i) ? LiveTileReadStatus.NotAsked : I32(r, i) switch
            {
                0 => LiveTileReadStatus.NotAsked,
                1 => LiveTileReadStatus.Read,
                2 => LiveTileReadStatus.Failed,
                3 => LiveTileReadStatus.Off,
                4 => LiveTileReadStatus.NotPermitted,
                _ => LiveTileReadStatus.Failed,
            };

        /// <summary>
        /// Step 2b, 4.4: the text round trip (S3 amended): <see cref="SqlSessionSafety.DefaultPrefix"/> then
        /// varbinary(64) parameter per distinct handle of <paramref name="keys"/>, padded with NULL. No text is logged or
        /// thrown from here (U3): a failure is the SqlClient exception, whose message holds no text.
        /// </summary>
        private static async Task<LiveTextBatch> ReadTextAsync(ServerTarget target, IReadOnlyList<LiveStatementKey> keys, CancellationToken ct)
        {
            var handles = new List<byte[]>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in keys)
                if (seen.Add(Convert.ToHexString(k.Handle))) handles.Add(k.Handle);
            if (handles.Count > LiveSampleMath.TextBatchMaxKeys) throw new InvalidOperationException("too many handles for one text batch");
            int pad = handles.Count <= 5 ? 5 : LiveSampleMath.TextBatchMaxKeys;
            await using var sql = new SqlConnection(target.Record.GetConnectionString(target.Server, "master"));
            await sql.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = sql.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + (pad == 5 ? TextBatch5Sql : TextBatch50Sql);
            cmd.CommandTimeout = 30;
            for (int i = 1; i <= pad; i++)
                cmd.Parameters.Add("@h" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), SqlDbType.VarBinary, 64).Value =
                    i <= handles.Count ? handles[i - 1] : DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await MapTextAsync(r, handles, ct).ConfigureAwait(false);
        }

        internal static async Task<LiveTextBatch> MapTextAsync(DbDataReader r, IReadOnlyList<byte[]> handles, CancellationToken ct)
        {
            CheckColumns(r, TextColumns, TextBatch, "1");
            var texts = new List<LiveHandleText>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var k = I32(r, 0);
                if (k >= 1 && k <= handles.Count) texts.Add(new LiveHandleText(handles[k - 1], Str(r, 1)));
            }
            var own = await ReadOwnCostAsync(r, TextBatch, ct).ConfigureAwait(false);
            return new LiveTextBatch(texts, own);
        }

        private static int I32(DbDataReader r, int i) => SqlIntReader.Int32At(r, i);
        private static long I64(DbDataReader r, int i) => SqlIntReader.Int64At(r, i);
        private static long? NI64(DbDataReader r, int i) => r.IsDBNull(i) ? null : SqlIntReader.Int64At(r, i);
        private static bool? Bit(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToBoolean(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
        private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

        public void Dispose()
        {
            ServerLoop[] loops;
            lock (_gate)
            {
                _disposed = true;
                loops = _loops.Values.ToArray();
                _loops.Clear();
            }
            foreach (var l in loops) { try { l.Cts.Cancel(); } catch (ObjectDisposedException) { /* the loop already ended and disposed its token source: nothing is left to cancel */ } }
        }

        /// <summary>One server's loop: its subscribers, its ring and its wake signal (all guarded by the sampler's lock).</summary>
        internal sealed class ServerLoop
        {
            private const int MaxInterned = 20_000;
            private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);

            public ServerLoop(string key, ServerTarget target) { Key = key; Target = target; }
            public string Key { get; }
            public ServerTarget Target { get; }
            public List<Subscription> Subscribers { get; } = new();
            public CancellationTokenSource Cts { get; } = new();
            public TaskCompletionSource<bool> Wake { get; set; } = NewWake();
            public LiveSample[] RingSnapshot { get; set; } = Array.Empty<LiveSample>();
            public LiveGapReason? LastGap { get; set; }
            public Task? Task { get; set; }

            /// <summary>Step 2b, 4.4: this server's statement texts (U2, U3); cleared with the ring (T11).</summary>
            public LiveTextCache Texts { get; } = new();
            /// <summary>X6: the text batch's last failure (its exception type name), or null while it works.</summary>
            public string? LastTextFailure { get; set; }
            /// <summary>4.5: the @ring_after the next ring read passes (-1 until a read returned a record).</summary>
            public long RingAfter { get; set; } = -1;
            /// <summary>4.5: the server clock of the last batch that was asked to read the ring.</summary>
            public DateTime? LastRingReadUtc { get; set; }
            /// <summary>X6: the ring read's last asked status.</summary>
            public LiveReadStatus LastRingStatus { get; set; }
            /// <summary>Y1, X6: the connections read's last status.</summary>
            public LiveReadStatus LastConnectionsStatus { get; set; }
            /// <summary>4.6: the slowest tick the cost budget holds this loop to (0: none). Guarded by the sampler's lock.</summary>
            public int StretchFloor { get; set; }
            /// <summary>4.6: the reason the floor holds (StretchDecision's text). Guarded by the sampler's lock.</summary>
            public string? StretchReason { get; set; }
            /// <summary>Step 4a, 4.2: the tile state (baselines and volume map); dies with the loop, never persisted.</summary>
            public LiveTileState TileState { get; set; } = LiveTileState.Empty;
            /// <summary>Step 4a, 4.1: the server clock of the last batch asked to read io, and of the last asked to read volumes.</summary>
            public DateTime? LastIoReadUtc { get; set; }
            /// <inheritdoc cref="LastIoReadUtc"/>
            public DateTime? LastVolReadUtc { get; set; }
            /// <summary>Step 4b (C1-M11): the server clock of the last batch that ran the chk read (LiveTileMath.ChkDue).</summary>
            public DateTime? LastChkReadUtc { get; set; }
            /// <summary>SR2: the io cadence in force (10 s until an io read's cost says otherwise).</summary>
            public TimeSpan IoReadEvery { get; set; } = LiveTileMath.IoReadEveryMin;
            /// <summary>SR2: the own CPU of the newest batches that read neither io nor volumes (at most PlainCostWindow).</summary>
            public List<double> PlainCosts { get; } = new();
            /// <summary>C3-M3: each tile read's last asked status (fields: NoteTileRead takes them by ref).</summary>
            public LiveTileReadStatus LastIoStatus, LastAgStatus, LastVolStatus;

            private readonly Dictionary<LiveStatementKey, LiveStatementKey> _keys = new();

            public LiveStatementKey InternKey(LiveStatementKey key)
            {
                lock (_keys)
                {
                    if (_keys.TryGetValue(key, out var have)) return have;
                    if (_keys.Count >= MaxInterned) _keys.Clear();
                    _keys[key] = key;
                    return key;
                }
            }

            public Subscription Add(LiveSessionSampler owner, int tick, Func<bool> isWatching, Func<LiveSample, Task> onSample)
            {
                var s = new Subscription(owner, this, tick, isWatching, onSample);
                Subscribers.Add(s);
                return s;
            }

            /// <summary>Wakes a waiting loop so it re-reads the tick and who watches (rows V3, V4).</summary>
            public void Poke() => Wake.TrySetResult(true);

            /// <summary>Strings are shared across the ring (one copy per distinct name, wait type, handle).</summary>
            public string? Intern(string? s)
            {
                if (s == null) return null;
                lock (_strings)
                {
                    if (_strings.TryGetValue(s, out var have)) return have;
                    if (_strings.Count >= MaxInterned) _strings.Clear();
                    _strings[s] = s;
                    return s;
                }
            }
        }

        /// <summary>One viewer's subscription. Dispose ends it; <see cref="ChangeTick"/> moves its tick without dropping the ring.</summary>
        public sealed class Subscription : IDisposable
        {
            private readonly LiveSessionSampler _owner;
            private readonly Func<bool> _isWatching;
            private int _tick;
            private int _disposed;

            internal Subscription(LiveSessionSampler owner, ServerLoop loop, int tick, Func<bool> isWatching, Func<LiveSample, Task> onSample)
            {
                _owner = owner;
                Loop = loop;
                _tick = tick;
                _isWatching = isWatching;
                OnSample = onSample;
            }

            internal ServerLoop Loop { get; }
            internal Func<LiveSample, Task> OnSample { get; }

            // Row B12's delivery queue: Pending, Pumping and SkippedDeliveries change only under DeliveryLock.
            internal object DeliveryLock { get; } = new();
            internal Queue<LiveSample> Pending { get; } = new();
            internal bool Pumping { get; set; }

            /// <summary>How many pending samples were dropped because the queue was full (row O3). For tests.</summary>
            internal int SkippedDeliveries { get; set; }

            /// <summary>How many samples wait for this subscriber's callback now (row O6). For tests.</summary>
            internal int PendingDeliveries { get { lock (DeliveryLock) return Pending.Count; } }

            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            /// <summary>This subscriber's tick in seconds.</summary>
            public int TickSeconds => Volatile.Read(ref _tick);

            /// <summary>A throw from the viewer's check reads as "not watching".</summary>
            internal bool Watching()
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                try { return _isWatching(); }
                catch { return false; }
            }

            /// <summary>Moves this subscriber to another tick (2, 5, 10 or 30; else throws).</summary>
            public void ChangeTick(int tickSeconds)
            {
                CheckTick(tickSeconds);
                Volatile.Write(ref _tick, tickSeconds);
                lock (_owner._gate) Loop.Poke();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _owner.Remove(this);
                // Row O6: no queued callback starts after Dispose returned; one the pump has already taken may still start or finish.
                lock (DeliveryLock) Pending.Clear();

            }
        }
    }
}
