/* In the name of God, the Merciful, the Compassionate */

// MissingIndexSnapshotReaderTests (lane missing-index-dmv-snapshots-survive-restart, proof row PR-B).
// The reader's mapping and filter, driven through MapAsync with a two-table DataTableReader shaped like the batch's two
// result sets (no server is contacted), and its top clamp: rows M2-6b, M2-6d, M2-11, M2-19 (mapping), M2-21, M2-22 and
// the sent top. Also the two shared pieces the reader splices: SqlSafeIdentifier (matches the value as given) and
// SqlServerRun.IdSql (the run id the CPU-history batch keys on too). Only both-edition types are named here.

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class MissingIndexSnapshotReaderTests
{
    private const string Run = "2026-11-20T08:00:00.000|123456789";
    private static readonly DateTime ServerNow = new(2026, 11, 26, 1, 2, 3, DateTimeKind.Unspecified);

    private sealed record R(object Db, object Schema, object Table, object Eq, object Ineq, object Incl,
        object Seeks, object Scans, object Impact, object Cost, object Score);

    private static R Ok(string table = "Orders", string eq = "[CustomerId]", string incl = "", double score = 100) =>
        new("Sales", "dbo", table, eq, "", incl, 10L, 2L, 50.0, 2.0, score);

    /// <summary>The batch's two result sets. Statement 1: run id, start, uptime, server clock, group and unresolved counts.</summary>
    private static DataTableReader Batch(object run, R[] rows, int unresolved = 0, int groups = 3, object? startUtc = null)
    {
        var info = new DataTable();
        info.Columns.Add("StartRaw", typeof(string));
        info.Columns.Add("StartUtc", typeof(DateTime));
        info.Columns.Add("UptimeMinutes", typeof(int));
        info.Columns.Add("ServerUtcNow", typeof(DateTime));
        info.Columns.Add("GroupCount", typeof(int));
        info.Columns.Add("UnresolvedCount", typeof(int));
        info.Rows.Add(run, startUtc ?? new DateTime(2026, 11, 20, 8, 0, 0), 8642, ServerNow, groups, unresolved);

        var set = new DataTable();
        foreach (var c in new[] { "DatabaseName", "SchemaName", "TableName", "EqualityColumns", "InequalityColumns", "IncludedColumns" })
            set.Columns.Add(c, typeof(string));
        set.Columns.Add("UserSeeks", typeof(long));
        set.Columns.Add("UserScans", typeof(long));
        set.Columns.Add("AvgImpact", typeof(double));
        set.Columns.Add("AvgTotalUserCost", typeof(double));
        set.Columns.Add("Score", typeof(double));
        foreach (var r in rows)
            set.Rows.Add(r.Db, r.Schema, r.Table, r.Eq, r.Ineq, r.Incl, r.Seeks, r.Scans, r.Impact, r.Cost, r.Score);
        return new DataTableReader(new[] { info, set });
    }

    private static Task<MissingIndexSnapshot> Map(DataTableReader r, int sentTop = MissingIndexSnapshotReader.MaxReadTop) =>
        MissingIndexSnapshotReader.MapAsync(r, sentTop, CancellationToken.None);

    [Fact]
    public async Task Statement_one_maps_the_run_id_the_clock_as_UTC_and_the_counts()
    {
        var s = await Map(Batch(Run, new[] { Ok() }, groups: 600));

        Assert.Equal(Run, s.StartRaw);
        Assert.Equal(new DateTime(2026, 11, 26, 1, 2, 3, DateTimeKind.Utc), s.ServerUtcNow);
        Assert.Equal(DateTimeKind.Utc, s.ServerUtcNow.Kind);
        Assert.Equal(DateTimeKind.Utc, s.StartUtc!.Value.Kind);
        Assert.Equal(8642, s.UptimeMinutes);
        Assert.Equal(600, s.GroupCount);
        Assert.Equal(0, s.UnresolvedCount);
        var row = Assert.Single(s.Rows);
        Assert.Equal(new[] { "CustomerId" }, row.EqualityColumns);
        Assert.Equal(10, row.UserSeeks);
        Assert.Equal(2, row.UserScans);
        Assert.Equal(100, row.Score);
        Assert.True(s.Complete);
    }

    [Fact]
    public async Task M2_6b_a_top_over_MaxReadTop_is_sent_and_returned_as_MaxReadTop()
    {
        Assert.Equal(MissingIndexSnapshotReader.MaxReadTop, MissingIndexSnapshotReader.ClampTop(5000));
        Assert.Equal(MissingIndexSnapshotReader.MaxReadTop, MissingIndexSnapshotReader.ClampTop(int.MaxValue));
        Assert.Equal(1, MissingIndexSnapshotReader.ClampTop(0));
        Assert.Equal(1, MissingIndexSnapshotReader.ClampTop(-3));
        Assert.Equal(25, MissingIndexSnapshotReader.ClampTop(25));

        // The sent top is what the snapshot reports, and Complete follows the one rule against it.
        var s = await Map(Batch(Run, new[] { Ok() }), MissingIndexSnapshotReader.ClampTop(5000));
        Assert.Equal(1000, s.ReadTop);
        Assert.True(s.Complete);
    }

    [Fact]
    public async Task The_sent_top_reached_makes_the_read_not_complete()
    {
        var rows = Enumerable.Range(0, 3).Select(i => Ok("T" + i)).ToArray();
        var full = await Map(Batch(Run, rows), sentTop: 3);
        Assert.Equal(3, full.RawRowCount);
        Assert.Equal(3, full.ReadTop);
        Assert.False(full.Complete);

        var under = await Map(Batch(Run, rows), sentTop: 4);
        Assert.True(under.Complete);
    }

    [Fact]
    public void M2_6d_MaxReadTop_stays_at_or_under_the_per_server_cap()
    {
        // A read larger than the cap could leave the store over MaxEntriesPerServer with every key in the read (never evicted).
        Assert.True(MissingIndexSnapshotReader.MaxReadTop <= MissingIndexHistory.MaxEntriesPerServer,
            $"MaxReadTop {MissingIndexSnapshotReader.MaxReadTop} is over MaxEntriesPerServer {MissingIndexHistory.MaxEntriesPerServer}");
    }

    [Fact]
    public async Task M2_11_unsafe_or_keyless_rows_are_dropped_before_the_merge_and_still_counted_as_read()
    {
        var s = await Map(Batch(Run, new[]
        {
            Ok("Orders"),
            Ok("Ord;ers"),                                           // unsafe table name
            Ok("Lines", eq: "[Order-Id]"),                           // unsafe key column
            Ok("Notes", incl: "[Body], [Ünïcode]"),                  // unsafe included column (non-ASCII)
            Ok("Keyless", eq: ""),                                   // no key column
            new R("", "dbo", "Blank", "[A]", "", "", 1L, 1L, 1.0, 1.0, 1.0),   // blank database
            new R("Sales", DBNull.Value, "NoSchema", "[A]", "", "", 1L, 1L, 1.0, 1.0, 1.0),
            Ok("Comma", eq: "[My,Col]"),                             // bracket-aware split keeps one token; the comma is unsafe
        }));

        Assert.Equal("Orders", Assert.Single(s.Rows).Table);
        Assert.Equal(8, s.RawRowCount);
    }

    [Fact]
    public async Task An_inequality_only_row_is_kept()
    {
        var s = await Map(Batch(Run, new[] { new R("Sales", "dbo", "Orders", "", "[OrderDate]", "[Total]", 3L, 0L, 40.0, 1.5, 7.0) }));
        var row = Assert.Single(s.Rows);
        Assert.Empty(row.EqualityColumns);
        Assert.Equal(new[] { "OrderDate" }, row.InequalityColumns);
        Assert.Equal(new[] { "Total" }, row.IncludedColumns);
    }

    [Fact]
    public async Task M2_19_a_NULL_or_empty_run_id_maps_to_null_and_the_read_is_not_complete()
    {
        foreach (var run in new object[] { DBNull.Value, "" })
        {
            var s = await Map(Batch(run, new[] { Ok() }));
            Assert.Null(s.StartRaw);
            Assert.False(s.Complete);
            Assert.Single(s.Rows);
        }
    }

    [Fact]
    public async Task M2_21_one_unresolved_row_makes_the_read_not_complete()
    {
        var s = await Map(Batch(Run, new[] { Ok() }, unresolved: 1));
        Assert.Equal(1, s.UnresolvedCount);
        Assert.False(s.Complete);
    }

    [Fact]
    public async Task M2_22_NULL_cost_impact_or_score_read_as_zero_and_the_row_is_kept()
    {
        var s = await Map(Batch(Run, new[] { new R("Sales", "dbo", "Orders", "[A]", "", "", 4L, 1L, DBNull.Value, DBNull.Value, DBNull.Value) }));
        var row = Assert.Single(s.Rows);
        Assert.Equal(0, row.AvgImpact);
        Assert.Equal(0, row.AvgTotalUserCost);
        Assert.Equal(0, row.Score);
        Assert.Equal(4, row.UserSeeks);
    }

    [Fact]
    public async Task A_NULL_start_maps_to_null()
    {
        var s = await Map(Batch(Run, new[] { Ok() }, startUtc: DBNull.Value));
        Assert.Null(s.StartUtc);
    }

    [Fact]
    public void The_batch_splices_the_one_run_id_ranks_by_the_score_and_sends_its_top()
    {
        Assert.StartsWith("SELECT " + SqlServerRun.IdSql + " AS StartRaw, ", MissingIndexSnapshotReader.Sql, StringComparison.Ordinal);
        Assert.Contains("SELECT TOP (@top) ", MissingIndexSnapshotReader.Sql, StringComparison.Ordinal);
        Assert.Contains("(migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans)) AS Score",
            MissingIndexSnapshotReader.Sql, StringComparison.Ordinal);
        Assert.EndsWith("ORDER BY Score DESC;", MissingIndexSnapshotReader.Sql, StringComparison.Ordinal);
        // The CPU-history batch keys its ring mark on the same run id.
        Assert.Contains(SqlServerRun.IdSql, ResourceHistoryCollectorService.CpuBatchSql, StringComparison.Ordinal);
    }

    [Fact]
    public void M2_12b_the_start_and_the_uptime_come_from_the_tick_counters_never_the_current_UTC_offset()
    {
        var sql = MissingIndexSnapshotReader.Sql;
        // A daylight-saving change between the instance start and the read moves the server's UTC offset; the tick
        // counters do not move. SECOND, not MILLISECOND: an int of milliseconds overflows after 24.8 days.
        Assert.Contains("DATEADD(SECOND, -CAST((si.ms_ticks - si.sqlserver_start_time_ms_ticks) / 1000 AS int), SYSUTCDATETIME()) AS StartUtc, ",
            sql, StringComparison.Ordinal);
        Assert.Contains("CAST((si.ms_ticks - si.sqlserver_start_time_ms_ticks) / 60000 AS int) AS UptimeMinutes, ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DATEDIFF(", sql, StringComparison.Ordinal);       // no difference of local clock times
        Assert.DoesNotContain("SYSDATETIME()", sql, StringComparison.Ordinal);   // the local clock is never read (SYSUTCDATETIME is)
        Assert.StartsWith("SELECT " + SqlServerRun.IdSql + " AS StartRaw, ", sql, StringComparison.Ordinal);   // the run id is unchanged
    }

    [Theory]
    [InlineData("Orders", true)]
    [InlineData("Order Lines", true)]
    [InlineData("a_b$c#d@e", true)]
    [InlineData(" Orders ", true)]          // as given: a space is in the charset
    [InlineData("Orders\n", false)]        // \z: no trailing-newline slip, and no trim
    [InlineData("dbo.Orders", false)]
    [InlineData("[Orders]", false)]
    [InlineData("O'Brien", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SqlSafeIdentifier_matches_the_value_as_given(string? value, bool expected)
    {
        Assert.Equal(expected, SqlSafeIdentifier.IsMatch(value));
    }

    [Fact]
    public void SqlSafeIdentifier_allows_at_most_128_characters()
    {
        Assert.True(SqlSafeIdentifier.IsMatch(new string('a', 128)));
        Assert.False(SqlSafeIdentifier.IsMatch(new string('a', 129)));
    }
}
