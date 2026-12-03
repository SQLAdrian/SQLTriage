/* In the name of God, the Merciful, the Compassionate */
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>
/// THE ONE QUERY-CONTEXT SERVICE (lane query-centric-drilldown, I1). For the costliest statements on a server it reads,
/// once per page read: the top statements (<see cref="CodeHotspotsSql.TopStatements"/>, over the shared monitoring rule,
/// I3), their statement-level plans (only the rows shown, capped, I7), the per-hash missing-index statistics on 2019+
/// (one read for all hashes), current blocking (one non-persisting read, QC-4) and the STORED blocking and deadlock
/// history (<see cref="BlockingHistoryService"/> only; it never calls BlockingForensicsService's pulls, which persist).
/// It then joins each statement through <see cref="QueryContextJoin"/>. No page builds any part of the join itself.
/// </summary>
public sealed class QueryContextService
{
    /// <summary>The stored-history window the page labels ("last 7 days").</summary>
    public const int HistoryDays = 7;

    public const int CommandTimeoutSeconds = 30;

    private readonly BlockingHistoryService _history;
    private readonly CodeHotspotsService _hotspots;
    private readonly ILogger<QueryContextService>? _log;

    public QueryContextService(BlockingHistoryService history, CodeHotspotsService hotspots, ILogger<QueryContextService>? log = null)
    {
        _history = history;
        _hotspots = hotspots;
        _log = log;
    }

    /// <summary>The top statements of <paramref name="server"/>, each joined (I1). With <paramref name="queryHash"/> and
    /// <paramref name="dbId"/> it reads that one query only (the one-query view of a statement outside the top 25).</summary>
    public async Task<TopQueriesResult> GetTopQueriesAsync(ServerConnection conn, string server, TopQuerySort sort,
        byte[]? queryHash = null, int? dbId = null, CancellationToken ct = default)
    {
        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);

        var rows = await GetRowsAsync(c, sort, queryHash, dbId, ct);
        // The reveal of what the shared monitoring rule left out, read by the Code Hotspots service (one source).
        var leftOut = queryHash is null ? await _hotspots.GetLeftOutAsync(conn, server, ct) : null;
        var plans = await GetPlansAsync(c, rows, ct);
        var (byHashSupported, byHash) = await GetByHashAsync(c, rows, ct);

        IReadOnlyList<CurrentBlockingRow> current = Array.Empty<CurrentBlockingRow>();
        string? currentError = null;
        try { current = await GetCurrentBlockingAsync(c, ct); }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_log, cex); throw; }
        catch (SqlException ex)
        {
            currentError = SafeErrorText.ForSharedStore(ex, _log);
            _log?.LogDebug(ex, "Current blocking read failed for {Server}", server);
        }

        var toUtc = DateTime.UtcNow;
        var fromUtc = toUtc.AddDays(-HistoryDays);
        var deadlocksRead = await _history.GetDeadlocksAsync(server, fromUtc, toUtc);
        var stored = deadlocksRead.Value;
        var deadlocks = new List<StoredDeadlock>();
        foreach (DataRow r in stored.Rows)
            deadlocks.Add(new StoredDeadlock(r["event_time"]?.ToString() ?? "", DeadlockReportParser.Parse(r["deadlock_xml"]?.ToString())));
        var eventsRead = await _history.GetEventsAsync(server, fromUtc, toUtc);
        var events = eventsRead.Value;

        var joins = new List<QueryJoin>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
            joins.Add(QueryContextJoin.Build(rows[i], plans[i].State, plans[i].Xml, byHash, deadlocks, events, current));

        var (history, currentBlockingError) = HistoryOutcome(
            deadlocksRead.CouldNotRead || eventsRead.CouldNotRead, deadlocks.Count + events.Count, currentError);
        return new TopQueriesResult
        {
            Queries = joins,
            LeftOut = leftOut,
            History = history,
            ByHashSupported = byHashSupported,
            CurrentBlockingError = currentBlockingError,
            // K14 (ruling T3-R11; census CappedHistoryReadCensusTests): both stored-history reads are capped, newest
            // first. A cut read undercounts a query's stored blocking and deadlocks, so its note goes to the page.
            BlockingCapNote = CappedRows.NoteOf(events),
            DeadlockCapNote = CappedRows.NoteOf(stored),
        };
    }

    /// <summary>
    /// INVARIANT (K7b, W7-07, lane antigravity-waves-1-7-land): a stored-history read that FAILED is
    /// <see cref="HistoryState.CouldNotRead"/> ("blocking history could not be read"), never NothingStored ("not
    /// captured"), and it is never reported as a failure of the LIVE read: <c>CurrentBlockingError</c> carries the
    /// current-blocking read's own error and nothing else. The one place the page read decides both.
    /// Guard: QueryContextHistoryCouldNotReadTests.
    /// </summary>
    internal static (HistoryState History, string? CurrentBlockingError) HistoryOutcome(
        bool historyCouldNotRead, int storedCount, string? currentError) =>
        (historyCouldNotRead ? HistoryState.CouldNotRead
            : storedCount == 0 ? HistoryState.NothingStored : HistoryState.Stored,
         currentError);

    /// <summary>THE ONE HASH-ONLY SEAM for the change verification loop (lane change-plan-3, C8) and the guarded XE capture
    /// (lane change-plan-4): the top query hashes of one database by total duration, read through
    /// <see cref="CodeHotspotsSql.TopHashes"/>, which returns query_hash, db_id and total_elapsed_ms ONLY. No statement
    /// text, plan or handle comes back (gate finding G-H1; it replaced ReadTopStatementsAsync, which read the statement text
    /// and threw it away). It never calls <see cref="GetTopQueriesAsync"/> (plans, blocking, deadlocks). Hash format:
    /// <see cref="QueryContextLinks.HashText"/>, the same "0x..." string TopStatements rows carry.
    /// Guard: SQLTriage.Tests.Gated.FreezeReadHashOnlyTests.</summary>
    internal static async Task<List<(string QueryHash, double TotalElapsedMs)>> ReadTopHashesAsync(SqlConnection c, int dbId, CancellationToken ct)
    {
        var rows = new List<(string QueryHash, double TotalElapsedMs)>();
        // Session-safety preamble in the method that sets the text (SessionSafetyCensusTests).
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.TopHashes, c) { CommandTimeout = CommandTimeoutSeconds };
        cmd.Parameters.Add("@dbid", SqlDbType.Int).Value = dbId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
            rows.Add((rdr.IsDBNull(0) ? "" : QueryContextLinks.HashText((byte[])rdr.GetValue(0)),
                      rdr.IsDBNull(2) ? 0 : Convert.ToDouble(rdr.GetValue(2))));
        return rows;
    }

    private static async Task<List<TopQueryRow>> GetRowsAsync(SqlConnection c, TopQuerySort sort, byte[]? hash, int? dbId, CancellationToken ct)
    {
        var rows = new List<TopQueryRow>();
        // Session-safety preamble in the method that sets the text (SessionSafetyCensusTests); TopStatements stays one
        // ldstr for CodeHotspotsSharedRuleTests.
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.TopStatements, c) { CommandTimeout = CommandTimeoutSeconds };
        cmd.Parameters.Add("@sort", SqlDbType.Int).Value = (int)sort;
        cmd.Parameters.Add("@hash", SqlDbType.Binary, 8).Value = (object?)hash ?? DBNull.Value;
        cmd.Parameters.Add("@dbid", SqlDbType.Int).Value = (object?)dbId ?? DBNull.Value;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var id = rdr.IsDBNull(1) ? -1 : Convert.ToInt32(rdr.GetValue(1));
            var name = rdr.IsDBNull(2) ? null : rdr.GetString(2);
            var vad = !rdr.IsDBNull(3) && Convert.ToInt32(rdr.GetValue(3)) == 1;
            rows.Add(new TopQueryRow(
                QueryHash: rdr.IsDBNull(0) ? "" : QueryContextLinks.HashText((byte[])rdr.GetValue(0)),
                DbId: id,
                Database: DatabaseLabel.For(id, name, vad),
                Statements: rdr.IsDBNull(4) ? 0 : Convert.ToInt32(rdr.GetValue(4)),
                Executions: rdr.IsDBNull(5) ? 0 : Convert.ToInt64(rdr.GetValue(5)),
                TotalCpuMs: rdr.IsDBNull(6) ? 0 : Convert.ToDouble(rdr.GetValue(6)),
                TotalElapsedMs: rdr.IsDBNull(7) ? 0 : Convert.ToDouble(rdr.GetValue(7)),
                Reads: rdr.IsDBNull(8) ? 0 : Convert.ToInt64(rdr.GetValue(8)),
                Writes: rdr.IsDBNull(9) ? 0 : Convert.ToInt64(rdr.GetValue(9)),
                SqlHandle: rdr.IsDBNull(10) ? Array.Empty<byte>() : (byte[])rdr.GetValue(10),
                PlanHandle: rdr.IsDBNull(11) ? Array.Empty<byte>() : (byte[])rdr.GetValue(11),
                StartOffset: rdr.IsDBNull(12) ? 0 : Convert.ToInt32(rdr.GetValue(12)),
                EndOffset: rdr.IsDBNull(13) ? -1 : Convert.ToInt32(rdr.GetValue(13)),
                StatementText: rdr.IsDBNull(14) ? "" : rdr.GetString(14),
                ObjectId: rdr.IsDBNull(15) ? null : Convert.ToInt32(rdr.GetValue(15))));
        }
        return rows;
    }

    /// <summary>Statement-level plans for the rows shown, in ONE read (I7).</summary>
    private static async Task<(PlanReadState State, string? Xml)[]> GetPlansAsync(SqlConnection c, IReadOnlyList<TopQueryRow> rows, CancellationToken ct)
    {
        var result = Enumerable.Repeat((PlanReadState.NotInCache, (string?)null), rows.Count).ToArray();
        if (rows.Count == 0) return result;
        var n = Math.Min(rows.Count, QueryContextSql.ListTop);
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryContextSql.PlanHead + QueryContextSql.PlanValues(n) + QueryContextSql.PlanTail, c)
        { CommandTimeout = CommandTimeoutSeconds };
        for (int i = 0; i < n; i++)
        {
            cmd.Parameters.Add("@h" + i, SqlDbType.VarBinary, 64).Value = rows[i].PlanHandle;
            cmd.Parameters.Add("@s" + i, SqlDbType.Int).Value = rows[i].StartOffset;
            cmd.Parameters.Add("@e" + i, SqlDbType.Int).Value = rows[i].EndOffset;
        }
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var i = Convert.ToInt32(rdr.GetValue(0));
            if (i < 0 || i >= n) continue;
            if (rdr.IsDBNull(1)) continue;                                   // no plan in cache
            result[i] = rdr.IsDBNull(2) ? (PlanReadState.TooLarge, null) : (PlanReadState.Read, rdr.GetString(2));
        }
        return result;
    }

    /// <summary>Missing indexes by query hash, 2019+ (QC-9), one read for every shown hash.</summary>
    private static async Task<(bool Supported, IReadOnlyList<ByHashMissingIndexRow> Rows)> GetByHashAsync(
        SqlConnection c, IReadOnlyList<TopQueryRow> rows, CancellationToken ct)
    {
        var list = new List<ByHashMissingIndexRow>();
        var hashes = string.Join(",", rows.Select(r => r.QueryHash).Where(h => h.Length > 0).Distinct());
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryContextSql.ByHash, c) { CommandTimeout = CommandTimeoutSeconds };
        cmd.Parameters.Add("@hashes", SqlDbType.NVarChar, -1).Value = hashes;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        var supported = await rdr.ReadAsync(ct) && Convert.ToInt32(rdr.GetValue(0)) == 1;
        if (supported && await rdr.NextResultAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                list.Add(new ByHashMissingIndexRow(
                    rdr.IsDBNull(0) ? "" : rdr.GetString(0),
                    rdr.IsDBNull(1) ? 0 : Convert.ToDouble(rdr.GetValue(1)),
                    rdr.IsDBNull(2) ? null : rdr.GetString(2),
                    rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    rdr.IsDBNull(4) ? null : rdr.GetString(4),
                    rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    rdr.IsDBNull(6) ? null : rdr.GetString(6),
                    rdr.IsDBNull(7) ? null : rdr.GetString(7)));
            }
        }
        return (supported, list);
    }

    /// <summary>Current blocking, one non-persisting read (QC-4).</summary>
    private static async Task<IReadOnlyList<CurrentBlockingRow>> GetCurrentBlockingAsync(SqlConnection c, CancellationToken ct)
    {
        var list = new List<CurrentBlockingRow>();
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + QueryContextSql.CurrentBlocking, c) { CommandTimeout = CommandTimeoutSeconds };
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            list.Add(new CurrentBlockingRow(
                Convert.ToInt32(rdr.GetValue(0)),
                rdr.IsDBNull(1) ? 0 : Convert.ToInt32(rdr.GetValue(1)),
                rdr.IsDBNull(2) ? null : rdr.GetString(2),
                rdr.IsDBNull(3) ? 0 : Convert.ToInt64(rdr.GetValue(3)),
                rdr.IsDBNull(4) ? null : rdr.GetString(4),
                rdr.IsDBNull(5) ? null : rdr.GetString(5),
                rdr.IsDBNull(6) ? 0 : Convert.ToInt32(rdr.GetValue(6)),
                rdr.IsDBNull(7) ? -1 : Convert.ToInt32(rdr.GetValue(7))));
        }
        return list;
    }
}
