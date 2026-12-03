/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The ONE way a retention purge of an encrypted store hands its freed pages back to the file system.
    ///
    /// <para><b>Invariant.</b> Every DELETE-based retention purge in a store opened through
    /// <c>SqliteCipherHelper.OpenEncrypted</c>/<c>OpenEncryptedAsync</c> is followed by a call to
    /// <see cref="Run(SqliteConnection)"/>, <see cref="Run(SqliteConnection, long)"/> or <see cref="RunAsync"/>, and no
    /// other product code issues <c>PRAGMA incremental_vacuum</c> itself. Census: <c>GovernanceHistoryPurgeVacuumCensusTests</c>
    /// (reads the product IL; lane desktop-service-folder-hang, 2026-10-09, widened from governance-history.db to every
    /// encrypted store by lane bundle-history-stores-honest, 2026-11-15).</para>
    ///
    /// <para><b>What it does.</b> Runs <c>PRAGMA incremental_vacuum</c> to completion (no page limit) and returns the
    /// pages it freed, measured as <c>freelist_count</c> before minus after. The critic's premise that the old
    /// <c>ExecuteNonQuery</c> call shape stepped the statement once and freed one page was REFUTED for this driver on
    /// 2026-10-09: on a 1,671-page freelist both that call and this helper reach zero
    /// (<c>SqliteIncrementalVacuumTests</c>). The helper exists to make it ONE call site and to report what it freed.
    /// On a file whose <c>auto_vacuum</c> is NONE it frees nothing. Since lane bundle-history-stores-honest no store
    /// stays NONE: <c>SqliteCipherHelper</c>'s key check sets INCREMENTAL on a fresh file before its first table (D1),
    /// and an existing file is rewritten once at start (<c>SqliteCipherHelper.ConvertStoresAtStart</c>, D2'). Guard:
    /// StoreIncrementalFormatTests.</para>
    ///
    /// <para><b>The start step calls it too.</b> <c>SqliteCipherHelper.EnsureIncrementalFormat</c> runs
    /// <see cref="Run(SqliteConnection, string, System.Func{string, long})"/> (guarded batches, D5) on every store file that holds free pages at start: that call is the test of
    /// whether the file can give its pages back (a file whose free-list map is damaged fails here with SQLite error 11
    /// on every purge, whatever its header says). Guard: StoreRepairAtStartTests.</para>
    ///
    /// <para><b>Invariant on governance-history.db</b> (lane wait-history-five-minute-sums, gate G2, shape row S29): every
    /// page return on governance-history.db goes through the guarded overload
    /// <see cref="Run(SqliteConnection, string, System.Func{string, long})"/>, never <see cref="Run(SqliteConnection)"/> or
    /// <see cref="RunAsync"/>: its purges (GovernanceHistoryService.PurgeOldRecords, WaitStatsHistoryService.PurgeOld,
    /// HistoricalPerformanceService.PurgeAsync) and the start step share one file, so one unbounded pass returns every
    /// page a guarded return deferred (a 319,312,392-byte WAL on a copy of a live store). Census:
    /// GovernanceHistoryPurgeVacuumCensusTests.Every_page_return_on_governance_history_db_goes_through_the_guarded_overload.</para>
    /// </summary>
    public static class SqliteIncrementalVacuum
    {
        private const string Sql = "PRAGMA incremental_vacuum;";
        private const string Free = "PRAGMA freelist_count;";

        /// <summary>Frees every page on the freelist (auto_vacuum=INCREMENTAL files only). Returns the pages freed.
        /// Also the full release after code-hotspots-cache.db's age prune (lane hotspots-cache-db-size, INV-B3; guard
        /// CodeHotspotsCacheSizeTests.Age_prune_of_a_stale_server_shrinks_the_file).</summary>
        public static long Run(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = Free;
            var before = System.Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText = Sql;
            cmd.ExecuteNonQuery();
            cmd.CommandText = Free;
            return before - System.Convert.ToInt64(cmd.ExecuteScalar());
        }

        /// <summary>Frees at most <paramref name="maxPages"/> pages from the freelist (auto_vacuum=INCREMENTAL files
        /// only) and returns the pages freed, measured the same way as <see cref="Run(SqliteConnection)"/>. Added
        /// 2026-10-21 for code-hotspots-cache.db (lane hotspots-cache-db-size, INV-B3): that store keeps a free-page
        /// reserve of one snapshot and releases only the excess, so it needs the bounded form. A value of zero or less
        /// frees nothing (SQLite reads <c>incremental_vacuum(0)</c> as "everything", so it is never sent).
        /// Guard: CodeHotspotsCacheSizeTests.Shrink_reaches_the_small_ceiling_within_two_writes.</summary>
        public static long Run(SqliteConnection conn, long maxPages)
        {
            if (maxPages <= 0) return 0;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = Free;
            var before = System.Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText = "PRAGMA incremental_vacuum(" + maxPages.ToString(System.Globalization.CultureInfo.InvariantCulture) + ");";
            cmd.ExecuteNonQuery();
            cmd.CommandText = Free;
            return before - System.Convert.ToInt64(cmd.ExecuteScalar());
        }

        /// <summary>The pages one batch of <see cref="Run(SqliteConnection, string, System.Func{string, long})"/> returns at most
        /// (lane wait-history-five-minute-sums, F8): 8,192 pages of 4,096 bytes is 32 MB, so a batch's WAL stays well under 64 MB.</summary>
        public const long BatchPages = 8192;

        private const string BatchSql = "PRAGMA incremental_vacuum(8192);";

        /// <summary>
        /// D5/F8 (lane wait-history-five-minute-sums, 2026-11-19): returns the free pages in BATCHES of <see cref="BatchPages"/>,
        /// each only while the store's volume has room for it, and empties the WAL after each. Before each batch: free disk
        /// (<paramref name="freeBytes"/> of <paramref name="path"/>) must be at least min(freelist, BatchPages) x page_size +
        /// <c>SqliteCipherHelper.ConvertDiskMarginBytes</c>, else it stops with <see cref="PageReturnStop.DiskShort"/>. After each
        /// batch: <c>PRAGMA wal_checkpoint(TRUNCATE)</c>; a busy result (a reader holds the WAL) stops it with
        /// <see cref="PageReturnStop.CheckpointBusy"/>. A batch that frees nothing stops it with
        /// <see cref="PageReturnStop.NoProgress"/>. There is no batch cap: it runs until the freelist is empty or a stop.
        /// SQLite errors propagate (the start step reads error 11 as a damaged free-list map). Callers: the start step
        /// (<c>SqliteCipherHelper.EnsureIncrementalFormat</c>) and the purges of governance-history.db (<c>WaitStatsHistoryService.PurgeOld</c>,
        /// <c>HistoricalPerformanceService.PurgeAsync</c>, <c>GovernanceHistoryService.PurgeOldRecords</c>). Guards: StoreRepairAtStartTests
        /// (S22, S23: the guard stops), WaitHistoryCompactionTests (S10: the batches), StoreIncrementalFormatTests (S29).
        /// </summary>
        public static PageReturn Run(SqliteConnection conn, string path, System.Func<string, long> freeBytes)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA page_size;";
            var pageSize = System.Convert.ToInt64(cmd.ExecuteScalar());
            long returned = 0;
            int batches = 0;
            while (true)
            {
                cmd.CommandText = Free;
                var free = System.Convert.ToInt64(cmd.ExecuteScalar());
                if (free == 0) return new PageReturn(returned, 0, batches, PageReturnStop.Done, 0, 0);
                var need = System.Math.Min(free, BatchPages) * pageSize + SQLTriage.Data.SqliteCipherHelper.ConvertDiskMarginBytes;
                var disk = freeBytes(path);
                if (disk < need) return new PageReturn(returned, free, batches, PageReturnStop.DiskShort, need, disk);

                cmd.CommandText = BatchSql;
                cmd.ExecuteNonQuery();
                batches++;
                cmd.CommandText = Free;
                var left = System.Convert.ToInt64(cmd.ExecuteScalar());
                returned += free - left;

                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                long busy;
                using (var r = cmd.ExecuteReader())
                    busy = r.Read() && !r.IsDBNull(0) ? r.GetInt64(0) : 0;
                if (busy != 0) return new PageReturn(returned, left, batches, PageReturnStop.CheckpointBusy, need, disk);
                if (left >= free) return new PageReturn(returned, left, batches, PageReturnStop.NoProgress, need, disk);
            }
        }

        /// <summary>Async twin of <see cref="Run(SqliteConnection)"/>.</summary>
        public static async Task<long> RunAsync(SqliteConnection conn, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = Free;
            var before = System.Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            cmd.CommandText = Sql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            cmd.CommandText = Free;
            return before - System.Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }
    }

    /// <summary>Why <see cref="SqliteIncrementalVacuum.Run(SqliteConnection, string, System.Func{string, long})"/> stopped.</summary>
    public enum PageReturnStop
    {
        /// <summary>The freelist is empty.</summary>
        Done,
        /// <summary>A batch freed nothing while free pages remain.</summary>
        NoProgress,
        /// <summary>The store's volume has too little free disk for the next batch: the rest stay free in the file.</summary>
        DiskShort,
        /// <summary>The WAL could not be emptied (a reader holds it): the rest stay free in the file.</summary>
        CheckpointBusy,
    }

    /// <summary>What a batched page return did: pages returned, pages left free, batches run, why it stopped, and (for a
    /// guard stop) the bytes the next batch needed and the bytes that were free.</summary>
    public readonly record struct PageReturn(long Returned, long Left, int Batches, PageReturnStop Stop, long NeedBytes, long FreeBytes)
    {
        /// <summary>True when a guard left pages free on purpose (disk short or the WAL held): no error, nothing to repair.</summary>
        public bool Deferred => Stop is PageReturnStop.DiskShort or PageReturnStop.CheckpointBusy;
    }
}
