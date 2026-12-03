/* In the name of God, the Merciful, the Compassionate */
/*
 * MissingIndexHistoryStore: SQLCipher-encrypted persistence of missing-index suggestions across instance restarts
 * (lane missing-index-dmv-snapshots-survive-restart, design D5). Opened through SqliteCipherHelper like every other store
 * (ConsolidationHistoryStore is the pattern). The service's own file, never a client database. Holds names, counters and
 * times only: no query text, no plan XML.
 *
 * It executes what MissingIndexHistory.Apply decides and decides nothing itself: SaveAsync runs the delete list, then the
 * upserts, in ONE transaction per server per poll; the cap and every retire rule live in Apply. Failures are logged and
 * swallowed (house pattern); a failed write leaves the prior state. Proved in Tests/SQLTriage.Tests/MissingIndexHistoryTests.cs.
 */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;

namespace SQLTriage.Data.Services;

public sealed class MissingIndexHistoryStore
{
    /// <summary>An entry whose LastSeenUtc (the server's clock) is older than this many days is purged.</summary>
    public const int RetentionDays = 30;

    private readonly ILogger<MissingIndexHistoryStore> _logger;
    private readonly string _connectionString;

    public MissingIndexHistoryStore(ILogger<MissingIndexHistoryStore> logger)
        : this(logger, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "missing-index-history.db"))
    {
    }

    /// <summary>Test seam (the house pattern): a store at <paramref name="dbPath"/>. Production uses the constructor above.</summary>
    internal MissingIndexHistoryStore(ILogger<MissingIndexHistoryStore> logger, string dbPath)
    {
        _logger = logger;
        _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            // The key columns are COLLATE NOCASE: the identity (MissingIndexKey) compares every part ignoring case.
            cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA auto_vacuum=INCREMENTAL;

                CREATE TABLE IF NOT EXISTS missing_index_history (
                    server_name         TEXT    NOT NULL COLLATE NOCASE,
                    database_name       TEXT    NOT NULL COLLATE NOCASE,
                    schema_name         TEXT    NOT NULL COLLATE NOCASE,
                    table_name          TEXT    NOT NULL COLLATE NOCASE,
                    equality_columns    TEXT    NOT NULL COLLATE NOCASE,
                    inequality_columns  TEXT    NOT NULL COLLATE NOCASE,
                    included_columns    TEXT    NOT NULL COLLATE NOCASE,
                    first_seen_utc      TEXT    NOT NULL,
                    last_seen_utc       TEXT    NOT NULL,
                    polls               INTEGER NOT NULL,
                    starts_seen         INTEGER NOT NULL,
                    cur_start_raw       TEXT    NOT NULL,
                    cur_seeks           INTEGER NOT NULL,
                    cur_scans           INTEGER NOT NULL,
                    prior_seeks         INTEGER NOT NULL,
                    prior_scans         INTEGER NOT NULL,
                    avg_impact          REAL    NOT NULL,
                    avg_total_user_cost REAL    NOT NULL,
                    last_score          REAL    NOT NULL,
                    PRIMARY KEY (server_name, database_name, schema_name, table_name,
                                 equality_columns, inequality_columns, included_columns)
                );
            ";
            cmd.ExecuteNonQuery();
            _logger.LogInformation("[MissingIndexHistory] history store schema initialised");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MissingIndexHistory] failed to initialise history store schema");
        }
    }

    /// <summary>
    /// Every stored entry for <paramref name="server"/> (NOCASE). Returns NULL when the store cannot be read, never an
    /// empty list in its place: an empty list would let the next merge insert every live suggestion as new and overwrite
    /// its first-seen time, so a caller that gets null merges and writes nothing.
    /// </summary>
    public async Task<List<MissingIndexHistoryEntry>?> GetEntriesAsync(string server, CancellationToken ct = default)
    {
        var list = new List<MissingIndexHistoryEntry>();
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT server_name, database_name, schema_name, table_name, equality_columns, inequality_columns, included_columns,
                       first_seen_utc, last_seen_utc, polls, starts_seen, cur_start_raw, cur_seeks, cur_scans, prior_seeks,
                       prior_scans, avg_impact, avg_total_user_cost, last_score
                FROM missing_index_history WHERE server_name = @s;";
            cmd.Parameters.AddWithValue("@s", server ?? "");
            using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                list.Add(new MissingIndexHistoryEntry
                {
                    Key = new MissingIndexKey(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3),
                        rd.GetString(4), rd.GetString(5), rd.GetString(6)),
                    FirstSeenUtc = ParseUtc(rd.GetString(7)),
                    LastSeenUtc = ParseUtc(rd.GetString(8)),
                    Polls = rd.GetInt32(9),
                    StartsSeen = rd.GetInt32(10),
                    CurStartRaw = rd.GetString(11),
                    CurSeeks = rd.GetInt64(12),
                    CurScans = rd.GetInt64(13),
                    PriorSeeks = rd.GetInt64(14),
                    PriorScans = rd.GetInt64(15),
                    AvgImpact = rd.GetDouble(16),
                    AvgTotalUserCost = rd.GetDouble(17),
                    LastScore = rd.GetDouble(18),
                });
            }
            return list;
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MissingIndexHistory] failed to read the stored entries for {Server}", server);
            return null;
        }
    }

    /// <summary>
    /// Executes one merge (MissingIndexHistory.Apply) in ONE transaction: the delete list, then INSERT OR REPLACE of each
    /// upsert. Returns false, with the prior state kept, when anything throws (logged, swallowed: M2-18).
    /// </summary>
    public async Task<bool> SaveAsync(MissingIndexMerge merge, CancellationToken ct = default)
    {
        if (merge is null || merge.IsEmpty) return true;
        try
        {
            using var conn = await SqliteCipherHelper.OpenEncryptedAsync(_connectionString);
            using var tx = conn.BeginTransaction();

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                // A retire (M2-5) or cap (M2-16) delete of a few rows inside the poll's own transaction; allow-listed in
                // GovernanceHistoryPurgeVacuumCensusTests (the upserts reuse the pages; PurgeOlderThan's vacuum returns the rest).
                del.CommandText = @"DELETE FROM missing_index_history
                    WHERE server_name = @s AND database_name = @d AND schema_name = @sc AND table_name = @t
                      AND equality_columns = @eq AND inequality_columns = @iq AND included_columns = @inc;";
                foreach (var k in merge.Deletes)
                {
                    del.Parameters.Clear();
                    AddKey(del, k);
                    await del.ExecuteNonQueryAsync(ct);
                }
            }

            using (var up = conn.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = @"
                    INSERT OR REPLACE INTO missing_index_history
                      (server_name, database_name, schema_name, table_name, equality_columns, inequality_columns, included_columns,
                       first_seen_utc, last_seen_utc, polls, starts_seen, cur_start_raw, cur_seeks, cur_scans, prior_seeks,
                       prior_scans, avg_impact, avg_total_user_cost, last_score)
                    VALUES (@s,@d,@sc,@t,@eq,@iq,@inc,@first,@last,@polls,@starts,@run,@cs,@cn,@ps,@pn,@imp,@cost,@score);";
                foreach (var e in merge.Upserts)
                {
                    up.Parameters.Clear();
                    AddKey(up, e.Key);
                    up.Parameters.AddWithValue("@first", ToIso(e.FirstSeenUtc));
                    up.Parameters.AddWithValue("@last", ToIso(e.LastSeenUtc));
                    up.Parameters.AddWithValue("@polls", e.Polls);
                    up.Parameters.AddWithValue("@starts", e.StartsSeen);
                    up.Parameters.AddWithValue("@run", e.CurStartRaw);
                    up.Parameters.AddWithValue("@cs", e.CurSeeks);
                    up.Parameters.AddWithValue("@cn", e.CurScans);
                    up.Parameters.AddWithValue("@ps", e.PriorSeeks);
                    up.Parameters.AddWithValue("@pn", e.PriorScans);
                    up.Parameters.AddWithValue("@imp", e.AvgImpact);
                    up.Parameters.AddWithValue("@cost", e.AvgTotalUserCost);
                    up.Parameters.AddWithValue("@score", e.LastScore);
                    await up.ExecuteNonQueryAsync(ct);
                }
            }

            tx.Commit();
            return true;
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MissingIndexHistory] failed to persist a merge ({Upserts} upserts, {Deletes} deletes)",
                merge.Upserts.Count, merge.Deletes.Count);
            return false;
        }
    }

    /// <summary>
    /// Deletes every entry whose LastSeenUtc is older than <paramref name="retentionDays"/> days before the app's UtcNow
    /// (M2-15; M2-15b: a server unread that long, or a server clock that far behind, loses its entries), then returns the
    /// freed pages. <paramref name="retentionDays"/> is clamped to at least 1, so 0 or a negative never empties the store
    /// (M2-15). Returns the rows deleted; 0 on failure (logged).
    /// </summary>
    public int PurgeOlderThan(int retentionDays)
    {
        retentionDays = Math.Max(1, retentionDays);
        try
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM missing_index_history WHERE last_seen_utc < @cut;";
            cmd.Parameters.AddWithValue("@cut", ToIso(DateTime.UtcNow.AddDays(-retentionDays)));
            var deleted = cmd.ExecuteNonQuery();
            // INV-H1: the freed pages go back to the disk through the one helper (census GovernanceHistoryPurgeVacuumCensusTests).
            SqliteIncrementalVacuum.Run(conn);
            return deleted;
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[MissingIndexHistory] purge failed"); return 0; }
    }

    private static void AddKey(SqliteCommand cmd, MissingIndexKey k)
    {
        cmd.Parameters.AddWithValue("@s", k.Server);
        cmd.Parameters.AddWithValue("@d", k.Database);
        cmd.Parameters.AddWithValue("@sc", k.Schema);
        cmd.Parameters.AddWithValue("@t", k.Table);
        cmd.Parameters.AddWithValue("@eq", k.EqualityColumns);
        cmd.Parameters.AddWithValue("@iq", k.InequalityColumns);
        cmd.Parameters.AddWithValue("@inc", k.IncludedColumns);
    }

    /// <summary>Every stored time is UTC in the round-trip form, so the purge's text comparison orders them.</summary>
    private static string ToIso(DateTime value) => MissingIndexHistory.AsUtc(value).ToString("o", CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string text) =>
        MissingIndexHistory.AsUtc(DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
