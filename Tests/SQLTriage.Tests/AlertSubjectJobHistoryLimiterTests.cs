/* In the name of God, the Merciful, the Compassionate */
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public class AlertSubjectJobHistoryLimiterTests
{
    [Fact]
    public void Catalogue_ResolvesJobHistoryLimiterAlert()
    {
        var entry = AlertSubjectCatalogue.EntryFor("agent_job_history_limiter_long");
        Assert.NotNull(entry);
        Assert.Equal(AlertSubjectKind.Session, entry!.Kind);
        Assert.Equal(AlertSubjectResolverKey.JobHistoryLimiter, entry.Resolver);
        Assert.Null(entry.UnresolvedReason);
        Assert.True(AlertSubjectResolver.Implements(entry.Resolver));
        Assert.False(string.IsNullOrWhiteSpace(entry.Advice));
    }

    [Fact]
    public void JobHistoryLimiterSql_TargetsLimiterProcedureInDmExecRequests()
    {
        Assert.Contains("sys.dm_exec_requests", AlertSubjectResolver.JobHistoryLimiterSql);
        Assert.Contains("msdb.dbo.sp_jobhistory_row_limiter", AlertSubjectResolver.JobHistoryLimiterSql);
        Assert.Contains("blocking_session_id", AlertSubjectResolver.JobHistoryLimiterSql);
    }

    [Fact]
    public void JobHistoryLimiterSubject_NullOrZeroSpid_ReturnsNull()
    {
        Assert.Null(AlertSubjectResolver.JobHistoryLimiterSubject(null));
        Assert.Null(AlertSubjectResolver.JobHistoryLimiterSubject(
            new AlertSubjectResolver.JobHistoryLimiterRow(0, 10, 0, 0, "msdb", null)));
    }

    [Fact]
    public void JobHistoryLimiterSubject_FormatsSessionWithAndWithoutWaiters()
    {
        var withWaiters = AlertSubjectResolver.JobHistoryLimiterSubject(
            new AlertSubjectResolver.JobHistoryLimiterRow(74, 125.4, 2, 80.2, "msdb", "LCK_M_IX"));
        Assert.NotNull(withWaiters);
        Assert.Single(withWaiters!.Objects);
        Assert.Equal("74", withWaiters.Objects[0].Object);
        Assert.Equal("session", withWaiters.Objects[0].Kind);
        Assert.Equal("125", withWaiters.Objects[0].Measure);
        Assert.Contains("Job history limiter SPID 74 running 125s", withWaiters.Sentence);
        Assert.Contains("blocking 2 sessions, max wait 80s", withWaiters.Sentence);
        Assert.Contains("[LCK_M_IX]", withWaiters.Sentence);

        var alone = AlertSubjectResolver.JobHistoryLimiterSubject(
            new AlertSubjectResolver.JobHistoryLimiterRow(55, 42.0, 0, 0.0, null, null));
        Assert.NotNull(alone);
        Assert.Equal("Job history limiter SPID 55 running 42s", alone!.Sentence);
    }
}
