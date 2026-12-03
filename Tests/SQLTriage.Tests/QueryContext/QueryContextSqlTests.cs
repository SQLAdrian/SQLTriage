/* In the name of God, the Merciful, the Compassionate */
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.PlanProbe;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The Top queries reads (lane query-centric-drilldown): I3, the list leaves SQLTriage's own and other monitoring
/// statements out through the ONE shared rule (never a copied predicate); I7, every read is bounded. The SQL is read as
/// text here; the monitoring placement is ALSO parsed by CodeHotspotsMonitoringFilterTests, whose theory now enumerates
/// <see cref="CodeHotspotsSql.TopStatements"/> with every other shared grain.
/// </summary>
public sealed class QueryContextSqlTests
{
    [Fact]
    public void I3_the_list_reads_the_plan_cache_only_through_the_shared_rows_and_filters_the_shared_flag()
    {
        CodeHotspotsSharedRuleTests.Breach(CodeHotspotsSql.TopStatements).Should().BeNull();
        CodeHotspotsMonitoringFilterTests.TermsBreach(CodeHotspotsSql.TopStatements).Should().BeNull();
        CodeHotspotsSql.TopStatements.Should().Contain("WHERE s.is_monitoring = 0");

        // Controls: a hand-copied predicate, and the flag dropped, are both seen.
        CodeHotspotsMonitoringFilterTests.TermsBreach(CodeHotspotsSql.TopStatements.Replace(
                "WHERE s.is_monitoring = 0", "WHERE s.stmt_text NOT LIKE N'" + MonitoringStatementRule.SysTerm + "'", StringComparison.Ordinal))
            .Should().NotBeNull("control: a copied predicate outside Rows is a breach");
    }

    [Fact]
    public void I7_the_list_is_top_bounded_and_groups_by_query_hash_and_database()
    {
        CodeHotspotsSql.TopStatements.Should().Contain("SELECT TOP (25)");
        QueryContextSql.ListTop.Should().Be(25);
        CodeHotspotsSql.TopStatements.Should().Contain("PARTITION BY s.query_hash, s.db_id");
        CodeHotspotsSql.TopStatements.Should().Contain("(@hash IS NULL OR s.query_hash = @hash)");
    }

    [Fact]
    public void I7_plans_are_statement_level_capped_and_only_for_the_rows_shown()
    {
        QueryContextSql.PlanTail.Should().Contain("sys.dm_exec_text_query_plan(v.h, v.s, v.e)",
            "statement-level plans, by the row's own offsets");
        QueryContextSql.PlanHead.Should().Contain("DATALENGTH(p.query_plan) <= " + PlanCacheReader.MaxPlanBytes + " THEN p.query_plan END",
            "the same per-plan byte cap PlanCacheReader applies");
        QueryContextSql.PlanValues(3).Should().Be("(0, @h0, @s0, @e0), (1, @h1, @s1, @e1), (2, @h2, @s2, @e2)");
        FluentActions.Invoking(() => QueryContextSql.PlanValues(QueryContextSql.ListTop + 1))
            .Should().Throw<ArgumentOutOfRangeException>("never more plans than rows shown");
        FluentActions.Invoking(() => QueryContextSql.PlanValues(0)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void I7_the_2019_source_is_gated_in_the_same_batch_and_read_once_for_all_hashes()
    {
        var sql = QueryContextSql.ByHash;
        var gate = sql.IndexOf("IF OBJECT_ID(N'sys.dm_db_missing_index_group_stats_query') IS NULL", StringComparison.Ordinal);
        gate.Should().BeGreaterThanOrEqualTo(0);
        sql.IndexOf("FROM sys.dm_db_missing_index_group_stats_query q", StringComparison.Ordinal).Should().BeGreaterThan(gate,
            "the DMV is named only inside the dynamic SQL after the gate, so a 2017 server answers 'not supported' instead of failing");
        sql.Should().Contain("STRING_SPLIT(@hashes").And.Contain("SELECT TOP (" + QueryContextSql.ByHashTop + ")");
    }

    [Fact]
    public void I7_current_blocking_is_top_bounded_and_carries_the_query_hash()
    {
        QueryContextSql.CurrentBlocking.Should().Contain("SELECT TOP (" + QueryContextSql.CurrentBlockingTop + ")")
            .And.Contain("r.query_hash").And.Contain("FROM sys.dm_exec_requests r");
    }

    [Fact]
    public void Links_are_built_by_the_one_helper_and_refuse_what_they_cannot_key()
    {
        QueryContextLinks.ForTable("MSI\\OLD2017", "db.dbo.T").Should().Be("/query-drilldown?server=MSI%5COLD2017&table=db.dbo.T");
        QueryContextLinks.ForTable("ALL", "db.dbo.T").Should().BeNull();
        QueryContextLinks.ForTable(null, "db.dbo.T").Should().BeNull();
        QueryContextLinks.ForTable("S", null).Should().BeNull();
        QueryContextLinks.ForQuery("S", "0x0102", 5).Should().Be("/query-drilldown?server=S&hash=0x0102&db=5");
        QueryContextLinks.ForQuery("S", "nope", 5).Should().BeNull();
        QueryContextLinks.ForQuery("S", "0x0102", null).Should().BeNull();
        QueryContextLinks.ParseHash("0xZZ").Should().BeNull();
        QueryContextLinks.HashText(new byte[] { 0xAB, 0x01 }).Should().Be("0xAB01");
    }
}
