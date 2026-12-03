/* In the name of God, the Merciful, the Compassionate */
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane app-blocking-forensics-qs-exclude-tooling): Blocking Forensics' Query Store lock-wait lister
/// (<see cref="BlockingForensicsService.QueryStoreLockWaitsSql"/>) leaves out monitoring and system-catalogue
/// statements by the shared rule (<see cref="MonitoringStatementRule"/>) and the Query Store internal-query flag.
/// </summary>
public sealed class BlockingForensicsQsExclusionTests
{
    [Fact]
    public void QueryStoreLockWaitsSql_contains_all_tooling_exclusion_terms_and_marker()
    {
        var sql = BlockingForensicsService.QueryStoreLockWaitsSql;

        Assert.Contains("AND q.is_internal_query = 0", sql);
        Assert.Contains("AND qt.query_sql_text NOT LIKE N'" + MonitoringStatementRule.SysTerm + "'", sql);
        Assert.Contains("AND qt.query_sql_text NOT LIKE N'" + MonitoringStatementRule.MarkerTerm + "'", sql);
        Assert.Contains("/* QS-RULES:QS-TOOLING-EXCLUSION */", sql);
    }
}
