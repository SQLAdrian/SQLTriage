/* In the name of God, the Merciful, the Compassionate */
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// I7 (bounded cost) of the one Query Store runtime-stats reader (lane top-queries-s2-query-store-trend): ONE command per
/// database carrying ALL of that database's hashes, never one per row, and no command at all for a database whose state
/// the id or the pre-check already decides. Runs without SQL through <see cref="FakeQueryStoreExecutor"/>, which issues
/// exactly what the real executor issues for a plan (the same <see cref="QueryStoreTrendMap.PrecheckState"/> skip).
/// Mutation m4 (one command per hash) turns <see cref="Twenty_five_rows_across_three_databases_are_exactly_three_commands"/> RED.
/// </summary>
public sealed class QueryStoreTrendBatchingTests
{
    internal static readonly QueryStoreTrendWindow Window =
        QueryStoreTrendWindow.EndingAt(new DateTimeOffset(2026, 10, 16, 5, 30, 0, TimeSpan.Zero));

    internal static string Hash(int i) => "0x" + i.ToString("X16");

    [Fact]
    public async Task Twenty_five_rows_across_three_databases_are_exactly_three_commands()
    {
        var rows = Enumerable.Range(0, 10).Select(i => (5, Hash(100 + i)))
            .Concat(Enumerable.Range(0, 10).Select(i => (6, Hash(200 + i))))
            .Concat(Enumerable.Range(0, 5).Select(i => (7, Hash(300 + i))))
            .ToList();
        rows.Should().HaveCount(25);
        var fake = new FakeQueryStoreExecutor();

        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window, rows);

        fake.Reads.Should().Be(1, "ONE connection per page read");
        fake.CommandsIssued.Should().Be(3, "one command per database, never one per row (I7)");
        var plan = fake.Plans.Single();
        plan.Commands.Should().HaveCount(3);
        foreach (var db in new[] { 5, 6, 7 })
            plan.Commands.Single(c => c.DbId == db).HashTexts.Should()
                .BeEquivalentTo(rows.Where(r => r.Item1 == db).Select(r => r.Item2));
        result.Databases.Should().HaveCount(3).And.OnlyContain(d => d.State == QueryStoreDbState.ReadWrite);
    }

    [Fact]
    public async Task A_row_with_database_id_minus_one_is_DatabaseUnknown_with_no_command()
    {
        var fake = new FakeQueryStoreExecutor();
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window,
            new[] { (-1, Hash(1)), (5, Hash(2)), (32767, Hash(3)) });

        fake.CommandsIssued.Should().Be(1);
        fake.Plans.Single().PrecheckDbIds.Should().Equal(5);
        result.For(-1, Hash(1)).Database!.State.Should().Be(QueryStoreDbState.DatabaseUnknown);
        result.For(32767, Hash(3)).Database!.State.Should().Be(QueryStoreDbState.DatabaseUnknown);
        result.For(5, Hash(2)).Database!.State.Should().Be(QueryStoreDbState.ReadWrite);
    }

    [Fact]
    public async Task Only_rows_whose_state_the_id_decides_read_nothing_at_all()
    {
        var fake = new FakeQueryStoreExecutor();
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window,
            new[] { (-1, Hash(1)), (1, Hash(2)), (2, Hash(3)) });

        fake.Reads.Should().Be(0, "no database needs asking, so no connection is opened");
        result.Databases.Select(d => (d.DbId, d.State)).Should().BeEquivalentTo(new[]
        {
            (-1, QueryStoreDbState.DatabaseUnknown), (1, QueryStoreDbState.Unsupported), (2, QueryStoreDbState.Unsupported),
        });
    }

    [Fact]
    public async Task A_database_the_precheck_rules_out_gets_no_command()
    {
        var fake = new FakeQueryStoreExecutor
        {
            Pre = id => id switch
            {
                6 => new QsPrecheckRow(id, "off", "OFFLINE", 1),
                7 => new QsPrecheckRow(id, "noaccess", "ONLINE", 0),
                8 => null,
                _ => new QsPrecheckRow(id, "db" + id, "ONLINE", 1),
            },
        };
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window,
            new[] { (5, Hash(1)), (6, Hash(2)), (7, Hash(3)), (8, Hash(4)) });

        fake.CommandsIssued.Should().Be(1);
        result.For(6, Hash(2)).Database!.State.Should().Be(QueryStoreDbState.DatabaseOffline);
        result.For(7, Hash(3)).Database!.State.Should().Be(QueryStoreDbState.NoPermission);
        result.For(8, Hash(4)).Database!.State.Should().Be(QueryStoreDbState.DatabaseUnknown);
    }

    [Fact]
    public async Task A_repeated_pair_is_one_hash_and_more_than_the_list_size_is_chunked()
    {
        var rows = Enumerable.Range(0, 30).Select(i => (5, Hash(i))).Append((5, Hash(0).ToLowerInvariant().Replace("0X", "0x"))).ToList();
        var fake = new FakeQueryStoreExecutor();
        await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window, rows);

        var plan = fake.Plans.Single();
        plan.Commands.Select(c => c.Hashes.Count).Should().Equal(QueryContextSql.ListTop, 5);
        plan.Commands.SelectMany(c => c.HashTexts).Should().OnlyHaveUniqueItems().And.HaveCount(30);
        plan.PrecheckDbIds.Should().Equal(5);
    }

    [Fact]
    public async Task A_hash_that_is_not_eight_bytes_is_never_sent()
    {
        var fake = new FakeQueryStoreExecutor();
        var result = await new QueryStoreRuntimeStatsReader(fake).ReadAsync(new ServerConnection(), "srv", Window,
            new[] { (5, ""), (5, "0x12"), (5, "nothex") });

        fake.Reads.Should().Be(0);
        result.Databases.Should().BeEmpty();
    }
}

/// <summary>A fake <see cref="IQueryStoreRuntimeStatsExecutor"/> that records the plan and issues, per plan command, exactly
/// what the real executor would (no command where <see cref="QueryStoreTrendMap.PrecheckState"/> decides).</summary>
internal sealed class FakeQueryStoreExecutor : IQueryStoreRuntimeStatsExecutor
{
    public List<QsReadPlan> Plans { get; } = new();
    public int Reads { get; private set; }
    public int CommandsIssued { get; private set; }
    public int Major { get; init; } = 16;
    public Func<int, QsPrecheckRow?> Pre { get; init; } = id => new QsPrecheckRow(id, "db" + id, "ONLINE", 1);
    public Func<QsDbCommand, QsRawDatabase> Outcome { get; init; } = c => new QsRawDatabase
    {
        DbId = c.DbId, Options = new QsOptionsRow(true, 2, "READ_WRITE", 0, "ALL", 1),
    };
    public Exception? Throw { get; init; }

    public Task<QsRawRead> ReadAsync(ServerConnection conn, string server, QsReadPlan plan, CancellationToken ct)
    {
        Reads++;
        Plans.Add(plan);
        if (Throw is not null) throw Throw;
        var pre = plan.PrecheckDbIds.Select(Pre).Where(p => p is not null).Select(p => p!).ToList();
        var dbs = new List<QsRawDatabase>();
        if (Major >= QueryStoreTrendMap.MinMajorVersion)
            foreach (var c in plan.Commands)
            {
                if (QueryStoreTrendMap.PrecheckState(pre.FirstOrDefault(p => p.DbId == c.DbId)) is not null) continue;
                CommandsIssued++;
                dbs.Add(Outcome(c));
            }
        return Task.FromResult(new QsRawRead { MajorVersion = Major, Precheck = pre, Databases = dbs });
    }
}
