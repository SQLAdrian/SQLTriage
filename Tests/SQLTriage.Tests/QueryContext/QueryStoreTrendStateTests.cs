/* In the name of God, the Merciful, the Compassionate */
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// I6 of the one Query Store runtime-stats reader (lane top-queries-s2-query-store-trend): every database gets a NAMED
/// state, never an empty chart, and every state has one sentence of why in <see cref="QueryContextText"/>. Runs without
/// SQL through <see cref="FakeQueryStoreExecutor"/>. Mutation m3 (an OFF store mapped as readable) turns
/// <see cref="An_off_store_is_the_Off_state_and_reads_nothing"/> RED.
/// </summary>
public sealed class QueryStoreTrendStateTests
{
    private static readonly string H = QueryStoreTrendBatchingTests.Hash(42);

    private static async Task<QueryStoreDatabaseTrend> ReadOne(FakeQueryStoreExecutor fake, int dbId = 5)
    {
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv",
            QueryStoreTrendBatchingTests.Window, new[] { (dbId, H) });
        return result.For(dbId, H).Database!;
    }

    private static FakeQueryStoreExecutor WithOptions(int? actualState, string? desc = null, bool hasRow = true, string capture = "ALL") =>
        new() { Outcome = c => new QsRawDatabase { DbId = c.DbId, Options = new QsOptionsRow(hasRow, actualState, desc, 0, capture, 1) } };

    private static FakeQueryStoreExecutor WithError(int number, string message = "boom") =>
        new() { Outcome = c => new QsRawDatabase { DbId = c.DbId, ErrorNumber = number, ErrorMessage = message } };

    [Fact]
    public async Task An_off_store_is_the_Off_state_and_reads_nothing()
    {
        var fake = WithOptions(0, "OFF");
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv",
            QueryStoreTrendBatchingTests.Window, new[] { (5, H) });
        var (db, q) = result.For(5, H);

        db!.State.Should().Be(QueryStoreDbState.Off, "O1: Query Store OFF is a named state, never an empty trend");
        db.IsRead.Should().BeFalse();
        db.Queries.Should().BeEmpty();
        q.Should().BeNull("an OFF store is not read, so there is no per-query trend, not even NoHistory");
        QueryContextText.QsStateSentence(db).Should().Be(QueryContextText.QsOff);
    }

    [Theory]
    [InlineData(1, "READ_ONLY")]
    [InlineData(5, "SOME_LATER_STATE")]
    public async Task A_read_only_store_is_read_and_named(int actual, string desc)
    {
        var db = await ReadOne(WithOptions(actual, desc));
        db.State.Should().Be(QueryStoreDbState.ReadOnly);
        db.IsRead.Should().BeTrue();
        QueryContextText.QsStateSentence(db).Should().Contain(desc);
    }

    [Fact]
    public async Task A_read_capture_secondary_store_still_captures_so_it_is_ReadWrite_with_no_note()
    {
        // Gate F3 (2026-10-16): actual_state 4 records new history, so "records nothing new" would be false.
        var db = await ReadOne(WithOptions(4, "READ_CAPTURE_SECONDARY"));
        db.State.Should().Be(QueryStoreDbState.ReadWrite);
        db.IsRead.Should().BeTrue();
    }

    [Fact]
    public async Task A_readable_store_with_no_rows_for_the_hash_is_NoHistory_naming_the_capture_mode()
    {
        var fake = WithOptions(2, "READ_WRITE", capture: "AUTO");
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv",
            QueryStoreTrendBatchingTests.Window, new[] { (5, H) });
        var (db, q) = result.For(5, H);

        db!.State.Should().Be(QueryStoreDbState.ReadWrite);
        q!.NoHistory.Should().BeTrue();
        var sentence = QueryContextText.QsNoHistorySentence(db.CaptureMode);
        sentence.Should().StartWith(QueryContextText.QsNoHistory).And.EndWith(QueryContextText.QsCaptureAuto);
        sentence.Should().NotContainAny("did not run", "never ran", "not run");
        QueryContextText.QsNoHistorySentence("ALL").Should().Be(QueryContextText.QsNoHistory);
    }

    [Fact]
    public async Task An_error_store_is_the_Error_state()
        => (await ReadOne(WithOptions(3, "ERROR"))).State.Should().Be(QueryStoreDbState.Error);

    [Fact]
    public async Task A_server_older_than_2016_is_Unsupported_and_issues_no_database_command()
    {
        var fake = new FakeQueryStoreExecutor { Major = 12 };
        var db = await ReadOne(fake);
        db.State.Should().Be(QueryStoreDbState.Unsupported);
        db.ServerTooOld.Should().BeTrue();
        fake.CommandsIssued.Should().Be(0);
        QueryContextText.QsStateSentence(db).Should().Be(QueryContextText.QsUnsupportedServer);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Master_and_tempdb_are_Unsupported_by_id(int dbId)
    {
        var fake = new FakeQueryStoreExecutor();
        (await ReadOne(fake, dbId)).State.Should().Be(QueryStoreDbState.Unsupported);
        fake.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_database_with_no_query_store_options_row_is_Unsupported()
        => (await ReadOne(WithOptions(null, hasRow: false))).State.Should().Be(QueryStoreDbState.Unsupported);

    [Theory]
    [InlineData(229)]
    [InlineData(262)]
    [InlineData(297)]
    [InlineData(300)]
    [InlineData(916)]
    public async Task A_permission_error_is_NoPermission(int number)
        => (await ReadOne(WithError(number))).State.Should().Be(QueryStoreDbState.NoPermission);

    [Fact]
    public async Task No_access_in_the_precheck_is_NoPermission()
        => (await ReadOne(new FakeQueryStoreExecutor { Pre = id => new QsPrecheckRow(id, "x", "ONLINE", 0) }))
            .State.Should().Be(QueryStoreDbState.NoPermission);

    [Theory]
    [InlineData("OFFLINE")]
    [InlineData("RESTORING")]
    public async Task A_database_not_online_is_DatabaseOffline_with_its_state(string stateDesc)
    {
        var db = await ReadOne(new FakeQueryStoreExecutor { Pre = id => new QsPrecheckRow(id, "x", stateDesc, 1) });
        db.State.Should().Be(QueryStoreDbState.DatabaseOffline);
        QueryContextText.QsStateSentence(db).Should().Contain(stateDesc);
    }

    [Fact]
    public async Task An_offline_error_is_DatabaseOffline()
        => (await ReadOne(WithError(942))).State.Should().Be(QueryStoreDbState.DatabaseOffline);

    [Fact]
    public async Task A_database_the_server_no_longer_knows_is_DatabaseUnknown()
    {
        (await ReadOne(new FakeQueryStoreExecutor { Pre = _ => null })).State.Should().Be(QueryStoreDbState.DatabaseUnknown);
        (await ReadOne(new FakeQueryStoreExecutor { Outcome = c => new QsRawDatabase { DbId = c.DbId, DbFound = false } }))
            .State.Should().Be(QueryStoreDbState.DatabaseUnknown);
    }

    [Fact]
    public async Task Any_other_SQL_error_is_ReadFailed_with_its_message()
    {
        var db = await ReadOne(WithError(1222, "Lock request time out period exceeded."));
        db.State.Should().Be(QueryStoreDbState.ReadFailed);
        QueryContextText.QsStateSentence(db).Should().Be(QueryContextText.QsReadFailedPrefix + "Lock request time out period exceeded.");
    }

    [Fact]
    public async Task A_failed_connection_is_ReadFailed_for_every_database_it_would_have_read()
    {
        // A toast with no host makes the process a LAN process for good (one way), whatever ran before.
        _ = new SQLTriage.Data.ToastService();
        var fake = new FakeQueryStoreExecutor { Throw = new InvalidOperationException("cannot open") };
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv",
            QueryStoreTrendBatchingTests.Window, new[] { (5, H), (6, H), (-1, H) });
        result.For(5, H).Database!.State.Should().Be(QueryStoreDbState.ReadFailed);
        // INV-RA (lane handled-exception-text-in-results-and-api, build round 3): the fake's exception stands for the
        // connection's own failure (driver text), so the row carries the composed text, never "cannot open".
        result.For(6, H).Database!.Error.Should().NotContain("cannot open");
        SQLTriage.Data.Services.SafeErrorText.IsHouseSentence(result.For(6, H).Database!.Error!).Should().BeTrue(result.For(6, H).Database!.Error);
        result.For(-1, H).Database!.State.Should().Be(QueryStoreDbState.DatabaseUnknown);
    }

    [Fact]
    public async Task Cancellation_propagates_and_is_not_ReadFailed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var fake = new FakeQueryStoreExecutor { Throw = new OperationCanceledException(cts.Token) };
        var act = () => new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv",
            QueryStoreTrendBatchingTests.Window, new[] { (5, H) }, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Every_state_that_is_not_read_write_has_a_sentence_and_a_short_label()
    {
        foreach (var state in Enum.GetValues<QueryStoreDbState>().Where(s => s != QueryStoreDbState.ReadWrite))
        {
            var db = new QueryStoreDatabaseTrend { DbId = 5, State = state, StateDesc = "X", Error = "e" };
            QueryContextText.QsStateSentence(db).Should().NotBeNullOrWhiteSpace(state.ToString());
            QueryContextText.QsStateShort(state).Should().NotBeNullOrWhiteSpace(state.ToString());
        }
    }
}
