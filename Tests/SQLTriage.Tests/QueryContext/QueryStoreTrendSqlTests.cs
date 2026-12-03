/* In the name of God, the Merciful, the Compassionate */
using FluentAssertions;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The SQL of the one Query Store runtime-stats reader (lane top-queries-s2-query-store-trend, I7 and critic rulings C2,
/// C4, C6, C8, C17): aggregation IN SQL, hashes as binary(8) parameters in a VALUES list, the database named by id and
/// resolved with DB_NAME and QUOTENAME, the state gate before any Query Store view, and TOP caps one past the cap.
/// These pin the text; the live harness (QueryStoreTrendLiveTests) proves what it returns on OLD2017 and NEW2022.
/// </summary>
public sealed class QueryStoreTrendSqlTests
{
    [Fact]
    public void Both_result_sets_are_summed_in_SQL_across_plans_query_ids_and_execution_types()
    {
        var s = QueryStoreRuntimeStatsSql.DatabaseStatement(3);
        s.Should().Contain("SUM(rs.count_executions) AS executions");
        s.Should().Contain("SUM(rs.avg_duration * rs.count_executions) AS duration_us", "the average is execution-weighted");
        s.Should().Contain("SUM(rs.avg_cpu_time * rs.count_executions) AS cpu_us");
        s.Should().Contain("SUM(rs.avg_logical_io_reads * rs.count_executions) AS logical_reads");
        s.Should().Contain("GROUP BY q.query_hash, i.start_time, i.end_time", "one row per (query_hash, interval)");
        s.Should().Contain("GROUP BY q.query_hash, p.plan_id", "result set 2: one row per (query_hash, plan)");
        s.Should().Contain("MIN(i.start_time) AS first_start").And.Contain("MAX(i.start_time) AS last_start");
        s.Should().NotContain("execution_type", "execution types are summed, never split");
    }

    [Fact]
    public void Hashes_are_binary8_parameters_in_a_VALUES_list_never_text_parsed_in_SQL()
    {
        var s = QueryStoreRuntimeStatsSql.DatabaseStatement(3);
        s.Should().Contain("(VALUES (@h0), (@h1), (@h2))");
        QueryStoreRuntimeStatsSql.StatementParams(3).Should()
            .Be("@from datetimeoffset(7), @to datetimeoffset(7), @h0 binary(8), @h1 binary(8), @h2 binary(8)");
        foreach (var banned in new[] { "STRING_SPLIT", "OPENJSON", "STRING_AGG" })
        {
            s.Should().NotContainEquivalentOf(banned, "C2: compatibility level 130+ is not guaranteed in a user database");
            QueryStoreRuntimeStatsSql.DatabaseBatch(3).Should().NotContainEquivalentOf(banned);
        }
    }

    [Fact]
    public void The_database_is_named_by_id_and_resolved_in_SQL()
    {
        var b = QueryStoreRuntimeStatsSql.DatabaseBatch(2);
        b.Should().Contain("DECLARE @db sysname = DB_NAME(@dbid);");
        b.Should().Contain("QUOTENAME(@db) + N'.sys.sp_executesql'");
        b.Should().Contain("EXEC @proc @stmt, @params, @from = @from, @to = @to, @h0 = @h0, @h1 = @h1;");
        b.Should().Contain("SELECT CASE WHEN @db IS NULL THEN 0 ELSE 1 END AS db_found;");
    }

    [Fact]
    public void An_off_or_error_store_returns_before_any_query_store_view_is_read()
    {
        var s = QueryStoreRuntimeStatsSql.DatabaseStatement(1);
        var gate = s.IndexOf("IF @has = 0 OR @state IS NULL OR @state IN (0, 3) RETURN;", StringComparison.Ordinal);
        gate.Should().BeGreaterThan(s.IndexOf("FROM sys.database_query_store_options", StringComparison.Ordinal));
        gate.Should().BeLessThan(s.IndexOf("sys.query_store_query", StringComparison.Ordinal), "O1: OFF reads nothing");
        s.Should().Contain("query_capture_mode_desc").And.Contain("interval_length_minutes").And.Contain("readonly_reason");
    }

    [Fact]
    public void Both_result_sets_are_TOP_bounded_one_past_the_cap_newest_first()
    {
        var s = QueryStoreRuntimeStatsSql.DatabaseStatement(1);
        s.Should().Contain("SELECT TOP (" + (QueryStoreRuntimeStatsSql.IntervalRowCap + 1) + ") q.query_hash, i.start_time");
        s.Should().Contain("SELECT TOP (" + (QueryStoreRuntimeStatsSql.PlanRowCap + 1) + ") q.query_hash, p.plan_id");
        s.Should().Contain("ORDER BY i.start_time DESC;").And.Contain("ORDER BY MIN(i.start_time) DESC;");
        s.Should().Contain("WHERE i.start_time >= @from AND i.start_time < @to");
    }

    [Fact]
    public void The_precheck_reads_only_what_every_version_has()
    {
        var p = QueryStoreRuntimeStatsSql.Precheck(3);
        p.Should().Contain("SERVERPROPERTY('ProductMajorVersion')").And.Contain("HAS_DBACCESS(d.name)")
            .And.Contain("(VALUES (@d0), (@d1), (@d2))");
        p.Should().NotContainEquivalentOf("query_store", "C8: nothing that needs SQL Server 2016 is compiled in master's pre-check");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(26)]
    public void A_hash_count_outside_the_list_size_is_refused(int count)
    {
        ((Action)(() => QueryStoreRuntimeStatsSql.DatabaseStatement(count))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => QueryStoreRuntimeStatsSql.DatabaseBatch(count))).Should().Throw<ArgumentOutOfRangeException>();
    }
}
