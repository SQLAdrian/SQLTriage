/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane bundle-hotspots-collector (Work 3, 2026-10-26): the live database grain and its reveal come from ONE read,
/// <see cref="CodeHotspotsSql.DatabasesAndLeftOut"/>, grouped by (database id, monitoring flag). The SQL side (the flag is a
/// grouping key and filters nothing) is held by CodeHotspotsMonitoringFilterTests; this class holds the READER's side:
/// <see cref="CodeHotspotsService.SplitDatabasesAndLeftOutAsync"/> puts every flag-0 row in the database grain, every
/// flag-1 row in the reveal, nothing in both and nothing nowhere, keeping the query's order. Rows are fed through a
/// DataTable reader carrying the query's column names, so the split is tested without a server; the I3 equality of the
/// one-pass SQL against the two old queries was measured live (lane evidence sqlprobe/measurements.json).
/// </summary>
public sealed class CodeHotspotsServiceSplitTests
{
    private static DataTable Shape()
    {
        var t = new DataTable();
        t.Columns.Add("db_id", typeof(int));
        t.Columns.Add("is_monitoring", typeof(int));
        t.Columns.Add("stmt_count", typeof(int));
        t.Columns.Add("db", typeof(string));
        t.Columns.Add("vad", typeof(int));
        t.Columns.Add("objs", typeof(int));
        t.Columns.Add("execs", typeof(long));
        t.Columns.Add("total_cpu_ms", typeof(decimal));
        t.Columns.Add("avg_cpu_ms", typeof(decimal));
        t.Columns.Add("reads", typeof(long));
        t.Columns.Add("writes", typeof(long));
        return t;
    }

    [Fact]
    public async Task Flag_zero_rows_are_the_database_grain_and_flag_one_rows_are_the_reveal()
    {
        var t = Shape();
        // ORDER BY total_cpu_ms DESC across both halves, as the query returns it.
        t.Rows.Add(5, 0, 40, "appdb", 1, 3, 1000L, 900m, 0.9m, 500L, 7L);
        t.Rows.Add(1, 1, 12, "master", 1, 1, 300L, 400m, 1.3m, 90L, 0L);
        t.Rows.Add(1, 0, 4, "master", 1, 1, 20L, 50m, 2.5m, 10L, 0L);
        t.Rows.Add(5, 1, 3, "appdb", 1, 1, 9L, 30m, 3.3m, 4L, 0L);
        t.Rows.Add(9, 0, 2, DBNull.Value, 0, 1, 2L, 10m, 5m, 1L, 1L);

        using var rdr = t.CreateDataReader();
        var (dbs, left) = await CodeHotspotsService.SplitDatabasesAndLeftOutAsync(rdr);

        dbs.Select(d => d.DbId).Should().Equal(new int?[] { 5, 1, 9 }, "flag-0 rows, in the query's order");   // DbRow.DbId is int?
        dbs.Select(d => d.TotalCpuMs).Should().Equal(900d, 50d, 10d);
        dbs[0].Objects.Should().Be(3);
        dbs[0].Execs.Should().Be(1000);
        dbs[0].Reads.Should().Be(500);
        dbs[0].Writes.Should().Be(7);
        dbs[0].Name.Should().Be("appdb");
        dbs[2].Name.Should().NotBe("(unknown)", "an unnamed database is labelled by DatabaseLabel.For");

        left.Databases.Select(d => d.DbId).Should().Equal(new[] { 1, 5 }, "flag-1 rows, in the query's order");
        left.Databases.Select(d => d.Statements).Should().Equal(12, 3);
        left.Statements.Should().Be(15);
        left.CpuMs.Should().Be(430);

        (dbs.Count + left.Databases.Count).Should().Be(t.Rows.Count, "every row lands in exactly one half");
    }

    [Fact]
    public async Task A_server_with_nothing_left_out_has_an_empty_reveal_not_a_missing_one()
    {
        var t = Shape();
        t.Rows.Add(5, 0, 40, "appdb", 1, 3, 1000L, 900m, 0.9m, 500L, 7L);
        using var rdr = t.CreateDataReader();
        var (dbs, left) = await CodeHotspotsService.SplitDatabasesAndLeftOutAsync(rdr);
        dbs.Should().ContainSingle();
        left.Should().NotBeNull();
        left.Databases.Should().BeEmpty();
        left.Statements.Should().Be(0);
    }
}
