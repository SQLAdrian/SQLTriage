/* In the name of God, the Merciful, the Compassionate */
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

/// <summary>
/// Live DMV queries powering the /code-hotspots page.
/// Three drill levels: databases → objects → statements, all sourced from
/// sys.dm_exec_query_stats joined to sys.dm_exec_sql_text.
/// </summary>
public sealed class CodeHotspotsService
{
    private readonly ILogger<CodeHotspotsService>? _log;

    public CodeHotspotsService(ILogger<CodeHotspotsService>? log = null)
    {
        _log = log;
    }

    public sealed class DbRow
    {
        /// <summary>Display text from <see cref="DatabaseLabel.For"/>: the name, or the id with the reason.</summary>
        public string Name { get; set; } = "";
        /// <summary>Database id the rows count under (<see cref="CodeHotspotsSql.Rows"/>); -1 = not recorded; null only in mock data.</summary>
        public int? DbId { get; set; }
        /// <summary>Why the row has no name, or null when it has one.</summary>
        public string? Reason { get; set; }
        /// <summary>The drill key: the id, never the name (two unnamed databases must not open together).</summary>
        public string Key => DbId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Name;
        public int Objects { get; set; }
        public long Execs { get; set; }
        public double TotalCpuMs { get; set; }
        public double AvgCpuMs { get; set; }
        public long Reads { get; set; }
        public long Writes { get; set; }
    }

    public sealed class ObjRow
    {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        /// <summary>Object id; null for the ad-hoc pseudo-object and in mock data.</summary>
        public int? ObjectId { get; set; }
        /// <summary>True for the "Ad-hoc and prepared statements" pseudo-object.</summary>
        public bool AdHoc { get; set; }
        /// <summary>The drill key: the object id, or "adhoc", never the name.</summary>
        public string Key => ObjectId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (AdHoc ? AdHocKey : Name);
        public int Statements { get; set; }
        public long Execs { get; set; }
        public double TotalCpuMs { get; set; }
        public double AvgCpuMs { get; set; }
        public long Reads { get; set; }
        public long Writes { get; set; }
    }

    /// <summary>Drill key of the ad-hoc pseudo-object.</summary>
    public const string AdHocKey = "adhoc";

    /// <summary>One database's share of what the monitoring rule left out (<see cref="MonitoringStatementRule"/>).</summary>
    public sealed class LeftOutDb
    {
        /// <summary>Display text from <see cref="DatabaseLabel.For"/>.</summary>
        public string Name { get; set; } = "";
        public int DbId { get; set; }
        public int Statements { get; set; }
        public double CpuMs { get; set; }
    }

    /// <summary>What a view left out, server-wide: the statements the monitoring rule flagged, their CPU and the
    /// per-database split. The live view fills it from <see cref="CodeHotspotsSql.DatabasesAndLeftOut"/>, the delta view from
    /// <see cref="CodeHotspotsCacheService.ComputeDeltaLeftOut"/>, so neither view hides a statement silently.</summary>
    public sealed class LeftOutSummary
    {
        public List<LeftOutDb> Databases { get; init; } = new();
        public int Statements => Databases.Sum(d => d.Statements);
        public double CpuMs => Databases.Sum(d => d.CpuMs);
    }

    public sealed class StatementRow
    {
        public string Name { get; set; } = "";
        public string Snippet { get; set; } = "";
        public long Execs { get; set; }
        public double TotalCpuMs { get; set; }
        public double AvgCpuMs { get; set; }
        public long Reads { get; set; }
        public long Writes { get; set; }
        public double PctOfTotal { get; set; }
        /// <summary>The statement's query_hash as "0x..." (lane query-centric-drilldown, R7): the key of its Top queries
        /// view. Null in the delta view and in mock data, which carry no hash, so no link is offered there.</summary>
        public string? QueryHash { get; set; }
        /// <summary>Database id the statement counts under (<see cref="CodeHotspotsSql.Rows"/>); null with no hash.</summary>
        public int? DbId { get; set; }
    }

    // INVARIANT (I1-I4, lane code-hotspots-unknown-database): every statement counts, under the database id
    // CodeHotspotsSql.Rows gives it; a database is labelled only by DatabaseLabel.For; drills go by id, never USE.
    // Guards: CodeHotspotsSharedRuleTests, DatabaseLabelTests, UnknownDatabaseLabelIlCensusTests.
    // EXCEPT monitoring (lane hotspots-own-queries): statements MonitoringStatementRule flags are left out of every
    // grain, by statement, and the reveal says how many and how much CPU. Guard: CodeHotspotsMonitoringFilterTests.
    /// <summary>
    /// The database grain AND what it left out, from ONE read of the plan cache (lane bundle-hotspots-collector, Work 3):
    /// <see cref="CodeHotspotsSql.DatabasesAndLeftOut"/> groups by (database id, monitoring flag) and filters nothing, and
    /// <see cref="SplitDatabasesAndLeftOutAsync"/> puts flag 0 rows in the grain and flag 1 rows in the reveal. The page
    /// calls this once per load; before, it read the plan cache twice. Guards: CodeHotspotsMonitoringFilterTests (the SQL),
    /// CodeHotspotsServiceSplitTests (the split).
    /// </summary>
    public async Task<(List<DbRow> Databases, LeftOutSummary LeftOut)> GetDatabasesAndLeftOutAsync(ServerConnection conn, string server, CancellationToken ct = default)
    {
        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);
        // Session-safety prefix (SessionSafetyCensusTests). DefaultPrefix is static readonly, so the CodeHotspotsSql
        // constant stays one ldstr for CodeHotspotsSharedRuleTests.
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.DatabasesAndLeftOut, c) { CommandTimeout = 30 };
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        return await SplitDatabasesAndLeftOutAsync(rdr, ct);
    }

    /// <summary>
    /// The split of <see cref="CodeHotspotsSql.DatabasesAndLeftOut"/>, by column NAME: a row whose <c>is_monitoring</c> is
    /// 0 is a database-grain row (monitoring left out), a row whose flag is 1 is that database's share of the reveal. The
    /// two halves keep the query's order (total CPU, descending). Pure over a reader, so a test feeds it rows. Guard:
    /// CodeHotspotsServiceSplitTests.
    /// </summary>
    internal static async Task<(List<DbRow> Databases, LeftOutSummary LeftOut)> SplitDatabasesAndLeftOutAsync(System.Data.Common.DbDataReader rdr, CancellationToken ct = default)
    {
        var rows = new List<DbRow>();
        var left = new List<LeftOutDb>();
        int oDb = rdr.GetOrdinal("db_id"), oFlag = rdr.GetOrdinal("is_monitoring"), oStmts = rdr.GetOrdinal("stmt_count"),
            oName = rdr.GetOrdinal("db"), oVad = rdr.GetOrdinal("vad"), oObjs = rdr.GetOrdinal("objs"),
            oExecs = rdr.GetOrdinal("execs"), oCpu = rdr.GetOrdinal("total_cpu_ms"), oAvg = rdr.GetOrdinal("avg_cpu_ms"),
            oReads = rdr.GetOrdinal("reads"), oWrites = rdr.GetOrdinal("writes");
        while (await rdr.ReadAsync(ct))
        {
            var dbId = rdr.IsDBNull(oDb) ? -1 : Convert.ToInt32(rdr.GetValue(oDb));
            var name = rdr.IsDBNull(oName) ? null : rdr.GetString(oName);
            var vad = !rdr.IsDBNull(oVad) && Convert.ToInt32(rdr.GetValue(oVad)) == 1;
            var cpuMs = rdr.IsDBNull(oCpu) ? 0 : Convert.ToDouble(rdr.GetValue(oCpu));
            var monitoring = !rdr.IsDBNull(oFlag) && Convert.ToInt32(rdr.GetValue(oFlag)) == 1;
            if (monitoring)
            {
                left.Add(new LeftOutDb
                {
                    Name = DatabaseLabel.For(dbId, name, vad),
                    DbId = dbId,
                    Statements = rdr.IsDBNull(oStmts) ? 0 : Convert.ToInt32(rdr.GetValue(oStmts)),
                    CpuMs = cpuMs,
                });
                continue;
            }
            rows.Add(new DbRow
            {
                Name = DatabaseLabel.For(dbId, name, vad),
                DbId = dbId,
                Reason = DatabaseLabel.Reason(dbId, name, vad),
                Objects = rdr.IsDBNull(oObjs) ? 0 : Convert.ToInt32(rdr.GetValue(oObjs)),
                Execs = rdr.IsDBNull(oExecs) ? 0 : Convert.ToInt64(rdr.GetValue(oExecs)),
                TotalCpuMs = cpuMs,
                AvgCpuMs = rdr.IsDBNull(oAvg) ? 0 : Convert.ToDouble(rdr.GetValue(oAvg)),
                Reads = rdr.IsDBNull(oReads) ? 0 : Convert.ToInt64(rdr.GetValue(oReads)),
                Writes = rdr.IsDBNull(oWrites) ? 0 : Convert.ToInt64(rdr.GetValue(oWrites))
            });
        }
        return (rows, new LeftOutSummary { Databases = left });
    }

    /// <summary>The database grain alone (the Performance Report's reader): the flag-0 half of
    /// <see cref="GetDatabasesAndLeftOutAsync"/>.</summary>
    public async Task<List<DbRow>> GetDatabasesAsync(ServerConnection conn, string server, CancellationToken ct = default)
        => (await GetDatabasesAndLeftOutAsync(conn, server, ct)).Databases;

    /// <summary>What the grains left out on this server, alone (the Top queries reader): the statements
    /// <see cref="MonitoringStatementRule"/> flagged, the flag-1 half of <see cref="GetDatabasesAndLeftOutAsync"/>, read
    /// through the same <see cref="CodeHotspotsSql.Rows"/>. Guard: CodeHotspotsMonitoringFilterTests.</summary>
    public async Task<LeftOutSummary> GetLeftOutAsync(ServerConnection conn, string server, CancellationToken ct = default)
        => (await GetDatabasesAndLeftOutAsync(conn, server, ct)).LeftOut;

    /// <summary>Objects of one database, by id (no USE, so a database the login cannot name still drills).
    /// Statements with no object form one "Ad-hoc and prepared statements" row.</summary>
    public async Task<List<ObjRow>> GetObjectsAsync(ServerConnection conn, string server, int databaseId, CancellationToken ct = default)
    {
        var rows = new List<ObjRow>();
        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);
        // Session-safety prefix (SessionSafetyCensusTests; lane bundle-hotspots-collector took this method off the known-
        // unprefixed baseline). DefaultPrefix is static readonly, so the CodeHotspotsSql constant stays one ldstr for
        // CodeHotspotsSharedRuleTests.
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.Objects, c) { CommandTimeout = 30 };
        cmd.Parameters.Add("@dbid", SqlDbType.Int).Value = databaseId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            int? oid = rdr.IsDBNull(0) ? null : rdr.GetInt32(0);
            var otype = rdr.IsDBNull(2) ? null : rdr.GetString(2).Trim();
            rows.Add(new ObjRow
            {
                Name = ObjectLabel(oid, rdr.IsDBNull(1) ? null : rdr.GetString(1)),
                Kind = oid is null ? "AdHoc" : otype is null ? "Unknown" : MapObjectKind(otype),
                ObjectId = oid,
                AdHoc = oid is null,
                Statements = rdr.IsDBNull(3) ? 0 : rdr.GetInt32(3),
                Execs = rdr.IsDBNull(4) ? 0 : Convert.ToInt64(rdr.GetValue(4)),
                TotalCpuMs = rdr.IsDBNull(5) ? 0 : Convert.ToDouble(rdr.GetValue(5)),
                AvgCpuMs = rdr.IsDBNull(6) ? 0 : Convert.ToDouble(rdr.GetValue(6)),
                Reads = rdr.IsDBNull(7) ? 0 : Convert.ToInt64(rdr.GetValue(7)),
                Writes = rdr.IsDBNull(8) ? 0 : Convert.ToInt64(rdr.GetValue(8))
            });
        }
        return rows;
    }

    /// <summary>Statements of one object (or, with <paramref name="objectId"/> null, of the database's ad-hoc
    /// pseudo-object), by id.</summary>
    public async Task<List<StatementRow>> GetStatementsAsync(ServerConnection conn, string server, int databaseId, int? objectId, CancellationToken ct = default)
    {
        var rows = new List<StatementRow>();
        await using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
        await c.OpenAsync(ct);
        // Session-safety prefix (SessionSafetyCensusTests; lane bundle-hotspots-collector took this method off the known-
        // unprefixed baseline). DefaultPrefix is static readonly, so the CodeHotspotsSql constant stays one ldstr for
        // CodeHotspotsSharedRuleTests.
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + CodeHotspotsSql.Statements, c) { CommandTimeout = 30 };
        cmd.Parameters.Add("@dbid", SqlDbType.Int).Value = databaseId;
        cmd.Parameters.Add("@oid", SqlDbType.Int).Value = (object?)objectId ?? DBNull.Value;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var snippet = rdr.IsDBNull(0) ? "" : rdr.GetString(0);
            var hash = rdr.IsDBNull(1) ? null : QueryContext.QueryContextLinks.HashText((byte[])rdr.GetValue(1));
            rows.Add(new StatementRow
            {
                Name = ShortName(snippet),
                Snippet = snippet,
                QueryHash = hash,
                DbId = hash is null ? null : databaseId,
                Execs = rdr.IsDBNull(2) ? 0 : Convert.ToInt64(rdr.GetValue(2)),
                TotalCpuMs = rdr.IsDBNull(3) ? 0 : Convert.ToDouble(rdr.GetValue(3)),
                AvgCpuMs = rdr.IsDBNull(4) ? 0 : Convert.ToDouble(rdr.GetValue(4)),
                Reads = rdr.IsDBNull(5) ? 0 : Convert.ToInt64(rdr.GetValue(5)),
                Writes = rdr.IsDBNull(6) ? 0 : Convert.ToInt64(rdr.GetValue(6)),
                PctOfTotal = rdr.IsDBNull(7) ? 0 : Convert.ToDouble(rdr.GetValue(7))
            });
        }
        return rows;
    }

    /// <summary>Object label shared by the live and delta views: the name, else "object id N", else the ad-hoc
    /// pseudo-object. Guard: CodeHotspotsSharedRuleTests.</summary>
    internal static string ObjectLabel(int? objectId, string? schemaQualified)
    {
        if (!string.IsNullOrWhiteSpace(schemaQualified)) return schemaQualified;
        return objectId is null
            ? CodeHotspotsSql.AdHocLabel
            : "object id " + objectId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string MapObjectKind(string sysObjectsType) => sysObjectsType switch
    {
        "P" => "StoredProc",
        "FN" => "ScalarFn",
        "TF" => "TableFn",
        "IF" => "InlineFn",
        "TR" => "Trigger",
        "V" => "View",
        "PC" => "StoredProc",
        "FS" => "ScalarFn",
        "FT" => "TableFn",
        "TA" => "Trigger",
        _ => "Other"
    };

    // Single-line, ~60-char preview of the statement, used as the tile label.
    private static string ShortName(string snippet) => ShortNameForDelta(snippet);

    /// <summary>Same single-line preview rule, exposed for the cache delta adapter
    /// in <c>CodeHotspots.razor</c>. Kept internal so it doesn't widen the public API.</summary>
    internal static string ShortNameForDelta(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return "(unnamed)";
        var oneLine = System.Text.RegularExpressions.Regex.Replace(snippet, @"\s+", " ").Trim();
        return oneLine.Length <= 80 ? oneLine : oneLine[..77] + "...";
    }
}
