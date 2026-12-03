/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>A column data profiling may read (R6): its table's object id and names, whether it is varbinary, the table's
/// used pages (in-row + LOB + row-overflow, critic L6 PROVED) and the statistics object that LEADS on it (null = none).</summary>
public sealed record ProfileColumn(string Database, int ObjectId, string Schema, string Table, string Column, bool Binary, long UsedPages, int? StatsId)
{
    /// <summary>The reading's Object: "schema.table.column".</summary>
    public string Object => Schema + "." + Table + "." + Column;
}

/// <summary>
/// EVERY statement data profiling sends (lane change-plan-4 stage B1b; brief I5, R6, M1, H9). I5 SHAPES, NEVER VALUES: each
/// returns only counts and lengths computed on the server. In the statements below the profiled column appears ONLY as the
/// argument of LEN / DATALENGTH / COUNT_BIG or the operand of IS NULL, and the histogram key only under LEN(CAST(...)) and IS
/// NULL; a new statement here must keep that, and the structural test
/// <c>SQLTriage.Tests.Gated.ProfilingSqlShapeTests</c> parses each one with ScriptDom for a sentinel column and goes RED
/// otherwise (mutation m5). Identifiers go through <see cref="XEventService.BracketQuote"/> (one escaping helper, pinned by
/// XEventIdentifierEscapingTests); numbers are formatted invariant; no value is ever concatenated in.
/// <para>Every statement is sent with <see cref="SqlSessionSafety.DefaultPrefix"/> (READ UNCOMMITTED, LOCK_TIMEOUT) by
/// <see cref="SqlProfilingServer"/>.</para>
/// </summary>
public static class ProfilingSql
{
    /// <summary>R6: at most this many columns per capture, largest tables first.</summary>
    public const int MaxColumns = 20;
    /// <summary>R6 (orchestrator; critic L6): 16,384 pages = 128 MB. Above it no scan runs.</summary>
    public const long ScanCeilingPages = 16_384;
    /// <summary>A sample aims at about this many pages (8 MB) of a table over the ceiling.</summary>
    public const long SamplePages = 1_024;
    /// <summary>R6: the row cap of a sample.</summary>
    public const int SampleRowCap = 100_000;
    /// <summary>The column list's own cap per database (the 20 are chosen across databases from these).</summary>
    public const int ListCap = 200;

    /// <summary>
    /// The candidate columns of ONE database (the connection's current database), largest tables first: user tables, columns
    /// of type nvarchar/varchar/varbinary(max) and n/varchar of at least 1,000 characters (nvarchar max_length is in bytes),
    /// with the table's used pages and the unfiltered statistics object whose FIRST column is this one. Catalog reads only:
    /// sys.dm_db_partition_stats needs VIEW DATABASE STATE (PROVED 2026-10-21: error 262 without it).
    /// </summary>
    public static readonly string List = $@"SELECT TOP ({ListCap}) c.object_id, s.name AS schema_name, t.name AS table_name, c.name AS column_name,
 CASE WHEN c.system_type_id = 165 THEN 1 ELSE 0 END AS is_binary, p.used_pages,
 (SELECT TOP (1) sc.stats_id FROM sys.stats_columns AS sc JOIN sys.stats AS st ON st.object_id = sc.object_id AND st.stats_id = sc.stats_id
   WHERE sc.object_id = c.object_id AND sc.column_id = c.column_id AND sc.stats_column_id = 1 AND st.has_filter = 0 ORDER BY sc.stats_id) AS stats_id
FROM sys.columns AS c
JOIN sys.tables AS t ON t.object_id = c.object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
CROSS APPLY (SELECT SUM(ps.used_page_count) AS used_pages FROM sys.dm_db_partition_stats AS ps WHERE ps.object_id = t.object_id) AS p
WHERE t.is_ms_shipped = 0 AND c.system_type_id IN (165, 167, 231)
  AND (c.max_length = -1 OR (c.system_type_id = 167 AND c.max_length >= 1000) OR (c.system_type_id = 231 AND c.max_length >= 2000))
ORDER BY p.used_pages DESC, s.name, t.name, c.column_id;";

    /// <summary>This session's own CPU so far (R6: the own-CPU budget is its delta). A session always sees its own row
    /// (PROVED 2026-10-21 for a database user with no grant).</summary>
    public const string OwnCpu = "SELECT cpu_time FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";

    /// <summary>
    /// Method 1, STATISTICS (M1): the histogram of the statistics object leading on the column. Rows = the statistics' row
    /// count (sys.dm_db_stats_properties); null rows = that minus the non-NULL steps, because SQL Server 2017's
    /// dm_db_stats_histogram leaves the NULL step out (PROVED on 14.0.2140.2, 2026-10-21: 36,000 of 40,000 rows, 0 nulls;
    /// 2022 includes it), so reading the NULL step alone would say 0 % on 2017. Longest = MAX(LEN(CAST(range_high_key AS
    /// nvarchar(4000)))): LEN rejects sql_variant (Msg 8116), and keys are cut at 200 characters, so this is "at least".
    /// An empty histogram gives NULL rows (it is ALSO what a login without SELECT on the table gets: no histogram row, not
    /// an error, PROVED 2026-10-21), so the ladder falls to a sample.
    /// </summary>
    public static string Statistics(ProfileColumn c) => FormattableString.Invariant($@"SELECT CAST(MAX(sp.rows) AS float) AS rows_read,
 CAST(MAX(sp.rows) AS float) - SUM(CASE WHEN h.range_high_key IS NULL THEN 0 ELSE h.equal_rows + h.range_rows END) AS null_rows,
 CAST(MAX(LEN(CAST(h.range_high_key AS nvarchar(4000)))) AS float) AS max_len
FROM sys.dm_db_stats_properties({c.ObjectId}, {c.StatsId ?? 0}) AS sp
CROSS APPLY sys.dm_db_stats_histogram({c.ObjectId}, {c.StatsId ?? 0}) AS h;");

    /// <summary>Method 2, SAMPLE: TABLESAMPLE SYSTEM at about <see cref="SamplePages"/> pages, at most
    /// <see cref="SampleRowCap"/> rows. The inner query already reduces each row to its length and a NULL flag.</summary>
    public static string Sample(ProfileColumn c)
    {
        var percent = Math.Min(100.0, Math.Max(0.01, SamplePages * 100.0 / Math.Max(1, c.UsedPages))).ToString("0.####", CultureInfo.InvariantCulture);
        var col = XEventService.BracketQuote(c.Column);
        return $@"SELECT CAST(COUNT_BIG(*) AS float) AS rows_read, CAST(SUM(CAST(x.is_null AS bigint)) AS float) AS null_rows, CAST(MAX(x.len_value) AS float) AS max_len
FROM (SELECT TOP ({SampleRowCap.ToString(CultureInfo.InvariantCulture)}) {Length(c, col)} AS len_value, CASE WHEN {col} IS NULL THEN 1 ELSE 0 END AS is_null
      FROM {Table(c)} TABLESAMPLE SYSTEM ({percent} PERCENT)) AS x;";
    }

    /// <summary>Method 3, SCAN: exact. Only for a table at or under <see cref="ScanCeilingPages"/> (the reader checks).</summary>
    public static string Scan(ProfileColumn c)
    {
        var col = XEventService.BracketQuote(c.Column);
        return $@"SELECT CAST(COUNT_BIG(*) AS float) AS rows_read, CAST(COUNT_BIG(*) - COUNT_BIG({col}) AS float) AS null_rows, CAST(MAX({Length(c, col)}) AS float) AS max_len
FROM {Table(c)};";
    }

    /// <summary>The statement for a method.</summary>
    public static string For(ProfileColumn c, string method) => method switch
    {
        ProfileMethod.Statistics => Statistics(c),
        ProfileMethod.Sample => Sample(c),
        ProfileMethod.Scan => Scan(c),
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "unknown profiling method"),
    };

    /// <summary>LEN for text (characters), DATALENGTH for varbinary (bytes).</summary>
    private static string Length(ProfileColumn c, string quotedColumn) => (c.Binary ? "DATALENGTH(" : "LEN(") + quotedColumn + ")";

    private static string Table(ProfileColumn c) => XEventService.BracketQuote(c.Schema) + "." + XEventService.BracketQuote(c.Table);
}
