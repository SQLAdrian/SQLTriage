/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE BATCH READER AND EXECUTOR (lane bundle-alert-round-trips, member B, brief B-3/B-4/B-5, critic C4/C6/C12/C16), no
/// server. <see cref="AlertQueryBudget.ExecuteBatchAsync"/> runs for real; its one seam,
/// <see cref="AlertQueryBudget.ExecuteOverrideForTests"/>, stands in for the command alone and answers with the result sets
/// the server would send (a marker row before each member, an ERROR marker from a member's CATCH). The rule under test:
/// <b>a member's answer is exactly what <c>ExecuteScalar</c> returns alone, or "run alone"; an error in a member's scope
/// overrides any value already read for it and never touches a peer; a whole-batch fault sends every member to run
/// alone.</b> The live half (the same cases on real servers, batched against alone) is
/// <c>AlertBatchEquivalenceLiveTests</c>.
/// </summary>
public sealed class AlertBatchReaderTests
{
    private static readonly string[] Ids = { "m_one", "m_two", "m_three" };

    private static AlertBatchResultSet Marker(string id) => new(AlertQueryBudget.BatchMarkerColumn, new object?[] { "m", id });
    private static AlertBatchResultSet Error(string id, int number) => new(AlertQueryBudget.BatchMarkerColumn, new object?[] { "e", id, number });
    private static AlertBatchResultSet Set(object? value) => new("value", new[] { value });
    private static AlertBatchResultSet EmptySet() => new("value", null);

    private static async Task<(AlertBatchAnswer Answer, List<AlertQueryAttempt> Seen)> Run(Func<AlertQueryAttempt, object?> reply, params string[] ids)
    {
        var seen = new List<AlertQueryAttempt>();
        AlertQueryBudget.ExecuteOverrideForTests = a =>
        {
            seen.Add(a);
            var r = reply(a);
            return r is Exception ex ? Task.FromException<object?>(ex) : Task.FromResult(r);
        };
        try
        {
            using var never = new SqlConnection("Server=never-opened;");
            var members = (ids.Length == 0 ? Ids : ids).Select(i => new AlertBatchMember(i, "SELECT 1 AS value -- " + i)).ToList();
            return (await AlertQueryBudget.ExecuteBatchAsync(never, members, CancellationToken.None), seen);
        }
        finally { AlertQueryBudget.ExecuteOverrideForTests = null; }
    }

    private static object? ScalarOf(AlertBatchAnswer a, string id)
    {
        Assert.True(a.TryGetScalar(id, out var s), id + " should have been answered by the batch: " + a.WhyAlone(id));
        return s;
    }

    private static void Alone(AlertBatchAnswer a, string id) =>
        Assert.False(a.TryGetScalar(id, out _), id + " should run alone, but the batch answered it");

    [Fact]
    public async Task One_attempt_one_prefix_and_every_member_answered_with_its_own_first_value()
    {
        var (a, seen) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Set(11), Marker("m_two"), Set(22L), Marker("m_three"), Set(3.5),
        });
        Assert.Null(a.Fault);
        Assert.Equal(11, ScalarOf(a, "m_one"));
        Assert.Equal(22L, ScalarOf(a, "m_two"));
        Assert.Equal(3.5, ScalarOf(a, "m_three"));

        var attempt = Assert.Single(seen);   // ONE command for the whole group, no retry (brief B-3)
        Assert.Same(AlertQuerySite.Standard, attempt.Site);
        Assert.Equal(AlertQuerySite.Standard.BaseSeconds, attempt.TimeoutSeconds);
        Assert.Equal(1, attempt.Attempt);
        Assert.Equal(Ids, attempt.BatchMembers!.ToArray());
        Assert.StartsWith(SqlSessionSafety.DefaultPrefix, attempt.Sql);
        Assert.Equal(1, attempt.Sql.Split("SET TRANSACTION ISOLATION LEVEL").Length - 1);
        Assert.Equal(3, attempt.Sql.Split("EXEC sys.sp_executesql @q").Length - 1);
        Assert.Equal(3, attempt.Sql.Split("BEGIN CATCH").Length - 1);
        Assert.DoesNotContain("-- m_one", attempt.Sql);   // the query text travels as a parameter, never concatenated
    }

    [Fact]
    public async Task A_value_then_an_error_in_the_same_scope_runs_alone_and_the_peers_keep_their_values()
    {
        // Alone, ExecuteScalar THROWS on an error after its first result set (critic E1: 8134, 50000), so a value already
        // read must not stand: the member runs alone and throws the real SqlException there.
        var (a, _) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Set(1), Marker("m_two"), Set(2), Error("m_two", 8134), Marker("m_three"), Set(3),
        });
        Assert.Equal(1, ScalarOf(a, "m_one"));
        Alone(a, "m_two");
        Assert.Contains("8134", a.WhyAlone("m_two"));
        Assert.Equal(3, ScalarOf(a, "m_three"));
    }

    [Fact]
    public async Task An_error_on_the_second_row_runs_alone()
    {
        // The server sends row 1, the error is caught in the member's TRY, and its CATCH emits the error marker.
        var (a, _) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Set(1), Error("m_one", 8134), Marker("m_two"), Set(2), Marker("m_three"), Set(3),
        });
        Alone(a, "m_one");
        Assert.Equal(2, ScalarOf(a, "m_two"));
    }

    [Fact]
    public async Task An_error_before_any_result_runs_alone()
    {
        var (a, _) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Error("m_one", 50006), Marker("m_two"), Set(2), Marker("m_three"), Set(3),
        });
        Alone(a, "m_one");
        Assert.Equal(2, ScalarOf(a, "m_two"));
    }

    [Fact]
    public async Task No_result_set_and_PRINT_only_answer_null_as_ExecuteScalar_does()
    {
        // A PRINT is a message, not a result set, so a PRINT-only member and a member with no SELECT both reach the next
        // marker with nothing: ExecuteScalar alone returns null (critic E1, 'DECLARE; SET NOCOUNT ON' -> null).
        var (a, _) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Marker("m_two"), Set(2), Marker("m_three"),
        });
        Assert.Null(ScalarOf(a, "m_one"));
        Assert.Equal(2, ScalarOf(a, "m_two"));
        Assert.Null(ScalarOf(a, "m_three"));
    }

    [Fact]
    public async Task Only_the_first_result_set_counts_and_an_empty_first_set_is_null_not_the_next_one()
    {
        var (a, _) = await Run(_ => new List<AlertBatchResultSet>
        {
            Marker("m_one"), Set(1), Set(99), Marker("m_two"), EmptySet(), Set(98), Marker("m_three"), Set(DBNull.Value),
        });
        Assert.Equal(1, ScalarOf(a, "m_one"));
        Assert.Null(ScalarOf(a, "m_two"));
        Assert.Equal(DBNull.Value, ScalarOf(a, "m_three"));
    }

    [Fact]
    public async Task A_member_the_batch_never_reached_runs_alone()
    {
        var (a, _) = await Run(_ => new List<AlertBatchResultSet> { Marker("m_one"), Set(1), Marker("m_two"), Set(2) });
        Assert.Equal(1, ScalarOf(a, "m_one"));
        Assert.Equal(2, ScalarOf(a, "m_two"));
        Alone(a, "m_three");
    }

    [Fact]
    public async Task A_batch_timeout_sends_every_member_to_run_alone()
    {
        var (a, seen) = await Run(_ => ServerAnswerClassifierTests.MakeSqlException((-2, 11)));
        Assert.Single(seen);   // no batch retry (brief B-3)
        Assert.NotNull(a.Fault);
        foreach (var id in Ids) Alone(a, id);
    }

    [Fact]
    public async Task A_batch_that_loses_its_connection_or_answers_garbage_sends_every_member_to_run_alone()
    {
        var (lost, _) = await Run(_ => ServerAnswerClassifierTests.MakeSqlException((233, 20)));
        Assert.NotNull(lost.Fault);
        foreach (var id in Ids) Alone(lost, id);

        var (garbage, _) = await Run(_ => 42);
        Assert.NotNull(garbage.Fault);
        foreach (var id in Ids) Alone(garbage, id);
    }

    [Fact]
    public async Task Every_member_carries_attempt_one_and_the_batchs_shared_elapsed()
    {
        var (a, _) = await Run(_ => new List<AlertBatchResultSet> { Marker("m_one"), Set(1), Marker("m_two"), Set(2), Marker("m_three"), Set(3) });
        foreach (var id in Ids)
        {
            var answer = a.AnswerFor(id);
            Assert.NotNull(answer);
            Assert.Equal(1, answer!.Value.Attempts);
            Assert.Equal(a.Elapsed, answer.Value.LastAttemptElapsed);
        }
    }

    [Fact]
    public async Task The_batch_text_runs_each_member_in_its_own_scope_after_its_marker()
    {
        var text = AlertQueryBudget.BuildBatchSql(2);
        var m0 = text.IndexOf("@a0 AS [alert_id]", StringComparison.Ordinal);
        var x0 = text.IndexOf("EXEC sys.sp_executesql @q0", StringComparison.Ordinal);
        var c0 = text.IndexOf("ERROR_NUMBER()", StringComparison.Ordinal);
        var m1 = text.IndexOf("@a1 AS [alert_id]", StringComparison.Ordinal);
        Assert.True(m0 >= 0 && m0 < x0 && x0 < c0 && c0 < m1, "member 0: marker, then its scope, then its CATCH, then member 1's marker");
        Assert.Equal(2, text.Split("BEGIN TRY").Length - 1);
    }
}
