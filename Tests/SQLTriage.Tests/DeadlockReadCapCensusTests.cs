/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (K14, lane antigravity-waves-1-7-land; first held by <c>deadlock-read-cap-silent-per-hour</c>): the
/// deadlock read's cap notice is raised only when rows were really left unread: the read came back FULL
/// (<c>rowsRead == DeadlockReadCap</c>, counting every row the server returned) AND none of those rows was already
/// stored. A full read that overlaps what is stored reached back to events the store already holds, so nothing
/// older can be missing, and a notice there is a false alarm on every hourly tick (W2-02).
///
/// <para><b>What this class is.</b> Behaviour tests of the deadlock reader's row loop and notice rule. It is not
/// a census of capped reads: that is <see cref="CappedHistoryReadCensusTests"/>, whose first row is this reader.
/// That class also holds the check that both deadlock SQL texts cap at <c>DeadlockReadCap</c>, and the check of
/// the WIRING these tests cannot make (W2-03: the capture calls the rule on both of its paths, read from the IL).</para>
///
/// <para><b>The contract these tests state for the reader</b> (reached through <see cref="ITuple"/> and by
/// reflection, so this file builds before and after the reader changes): <c>ConsumeDeadlockRowsAsync</c> returns
/// <c>(inserted, rowsRead, alreadyStored)</c>, where <c>rowsRead</c> counts EVERY returned row (W2-13: an empty
/// <c>deadlock_xml</c> row still used one of the 500) and <c>alreadyStored</c> counts the rows the history store
/// refused as duplicates; and <c>CapNoticeFor(int rowsRead, int alreadyStored, string? innerCannotSee)</c> is the
/// rule.</para>
/// </summary>
public sealed class DeadlockReadCapCensusTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dlc-" + Guid.NewGuid().ToString("N"));
    private readonly List<BlockingHistoryService> _histories = new();

    public DeadlockReadCapCensusTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var h in _histories) { try { h.Dispose(); } catch { /* test cleanup */ } }
        try { SqliteConnection.ClearAllPools(); } catch { /* test cleanup */ }
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private const string Contract =
        "K14 contract: BlockingForensicsService.ConsumeDeadlockRowsAsync returns (inserted, rowsRead, alreadyStored) and "
        + "BlockingForensicsService.CapNoticeFor takes (int rowsRead, int alreadyStored, string? innerCannotSee)";

    private (BlockingForensicsService svc, BlockingHistoryService history) MakeService()
    {
        var manager = new ServerConnectionManager(
            NullLogger<ServerConnectionManager>.Instance,
            seats: null,
            connectionsFilePath: Path.Combine(_dir, $"server-connections-{Guid.NewGuid():N}.json"));
        var history = new BlockingHistoryService(
            NullLogger<BlockingHistoryService>.Instance,
            dbPath: Path.Combine(_dir, $"bh-{Guid.NewGuid():N}.db"));
        _histories.Add(history);
        var svc = new BlockingForensicsService(NullLogger<BlockingForensicsService>.Instance, manager, history);
        return (svc, history);
    }

    /// <summary><paramref name="rowCount"/> deadlock rows; the first <paramref name="emptyXmlRows"/> of them carry an
    /// empty <c>deadlock_xml</c>, as the server returns for an event whose report could not be shredded.</summary>
    private static DataTable BuildDeadlockTable(int rowCount, int emptyXmlRows = 0)
    {
        var table = new DataTable();
        table.Columns.Add("event_time", typeof(DateTime));
        table.Columns.Add("deadlock_xml", typeof(string));
        var t0 = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < rowCount; i++)
        {
            table.Rows.Add(t0.AddSeconds(i), i < emptyXmlRows ? "" : $"<deadlock id=\"{i}\" />");
        }
        return table;
    }

    /// <summary>Runs the reader's row loop and reads its result as (inserted, rowsRead, alreadyStored).</summary>
    private static async Task<(int Inserted, int RowsRead, int AlreadyStored)> Consume(
        BlockingForensicsService svc, DbDataReader reader, XeRingCoverage.Header?[]? ringHeader = null)
    {
        object boxed = await svc.ConsumeDeadlockRowsAsync(reader, "SQL01", ringHeader, CancellationToken.None);
        var result = (ITuple)boxed;
        Assert.True(result.Length >= 3, Contract + "; it returns " + result.Length + " values");
        return ((int)result[0]!, (int)result[1]!, (int)result[2]!);
    }

    /// <summary>The notice rule, with its K14 inputs.</summary>
    private static string? CapNotice(int rowsRead, int alreadyStored, string? innerCannotSee = null)
    {
        var rule = typeof(BlockingForensicsService)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "CapNoticeFor"
                && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(int), typeof(int), typeof(string) }));
        Assert.True(rule != null, Contract);
        return (string?)rule!.Invoke(null, new object?[] { rowsRead, alreadyStored, innerCannotSee });
    }

    // ── The K14 shape rows: {0, 499, 500 all new, 500 all already stored, 500 with 3 empty xml} ──────────

    [Fact]
    public async Task No_rows_raise_no_notice()
    {
        var (svc, _) = MakeService();
        using var reader = BuildDeadlockTable(0).CreateDataReader();
        var (inserted, rowsRead, alreadyStored) = await Consume(svc, reader);

        inserted.Should().Be(0);
        rowsRead.Should().Be(0);
        alreadyStored.Should().Be(0);
        CapNotice(rowsRead, alreadyStored).Should().BeNull();
    }

    [Fact]
    public async Task Below_cap_reads_all_rows_without_cap_notice()
    {
        var (svc, _) = MakeService();
        using var reader = BuildDeadlockTable(499).CreateDataReader();
        var (inserted, rowsRead, alreadyStored) = await Consume(svc, reader);

        inserted.Should().Be(499);
        rowsRead.Should().Be(499);
        alreadyStored.Should().Be(0);
        CapNotice(rowsRead, alreadyStored).Should().BeNull();
        CapNotice(rowsRead, alreadyStored, "Ring wrapped.").Should().Be("Ring wrapped.");
    }

    [Fact]
    public async Task A_full_read_of_rows_that_are_all_new_raises_the_cap_notice()
    {
        var (svc, _) = MakeService();
        using var reader = BuildDeadlockTable(BlockingForensicsService.DeadlockReadCap).CreateDataReader();
        var (inserted, rowsRead, alreadyStored) = await Consume(svc, reader);

        inserted.Should().Be(BlockingForensicsService.DeadlockReadCap);
        rowsRead.Should().Be(BlockingForensicsService.DeadlockReadCap);
        alreadyStored.Should().Be(0);
        CapNotice(rowsRead, alreadyStored).Should().Contain("500-event cap");
    }

    /// <summary>
    /// W2-02, the row that was pinned the wrong way round: the SAME 500 events read a second time. Every row is
    /// already stored, so the read overlapped the store and nothing older can have been lost: no notice. Before,
    /// this raised the notice on every hourly tick of any server whose system_health files hold 500 deadlocks.
    /// </summary>
    [Fact]
    public async Task A_full_read_of_rows_that_are_all_already_stored_raises_no_notice()
    {
        var (svc, _) = MakeService();
        var table = BuildDeadlockTable(BlockingForensicsService.DeadlockReadCap);

        using (var first = table.CreateDataReader())
        {
            var (inserted1, rowsRead1, alreadyStored1) = await Consume(svc, first);
            inserted1.Should().Be(BlockingForensicsService.DeadlockReadCap);
            CapNotice(rowsRead1, alreadyStored1).Should().Contain("500-event cap");
        }

        using (var second = table.CreateDataReader())
        {
            var (inserted2, rowsRead2, alreadyStored2) = await Consume(svc, second);
            inserted2.Should().Be(0);
            rowsRead2.Should().Be(BlockingForensicsService.DeadlockReadCap);
            alreadyStored2.Should().Be(BlockingForensicsService.DeadlockReadCap);
            CapNotice(rowsRead2, alreadyStored2).Should().BeNull("a full read that overlaps the store left nothing unread");
            CapNotice(rowsRead2, alreadyStored2, "Ring wrapped.").Should().Be("Ring wrapped.",
                "the ring buffer's own coverage sentence still passes through");
        }
    }

    /// <summary>W2-13: a row with an empty <c>deadlock_xml</c> still used one of the 500 the TOP allowed, so it
    /// counts as read. 497 stored and 3 empty is a FULL read, none of it already stored: the notice is owed.</summary>
    [Fact]
    public async Task A_full_read_with_three_empty_reports_counts_every_returned_row_and_raises_the_notice()
    {
        var (svc, _) = MakeService();
        using var reader = BuildDeadlockTable(BlockingForensicsService.DeadlockReadCap, emptyXmlRows: 3).CreateDataReader();
        var (inserted, rowsRead, alreadyStored) = await Consume(svc, reader);

        inserted.Should().Be(BlockingForensicsService.DeadlockReadCap - 3);
        rowsRead.Should().Be(BlockingForensicsService.DeadlockReadCap, "every row the server returned counts toward the cap");
        alreadyStored.Should().Be(0);
        CapNotice(rowsRead, alreadyStored).Should().Contain("500-event cap");
    }

    [Fact]
    public async Task Ring_buffer_fallback_combines_ring_coverage_notice_with_cap_notice()
    {
        var (svc, _) = MakeService();
        var headerTable = new DataTable();
        headerTable.Columns.Add("truncated", typeof(int));
        headerTable.Columns.Add("event_count", typeof(long));
        headerTable.Columns.Add("total_events_processed", typeof(long));
        headerTable.Rows.Add(0, 500L, 900L);

        var dataTable = BuildDeadlockTable(BlockingForensicsService.DeadlockReadCap);
        var ringHeader = new XeRingCoverage.Header?[1];
        using var reader = new DataTableReader(new[] { headerTable, dataTable });

        var (inserted, rowsRead, alreadyStored) = await Consume(svc, reader, ringHeader);
        inserted.Should().Be(BlockingForensicsService.DeadlockReadCap);
        rowsRead.Should().Be(BlockingForensicsService.DeadlockReadCap);

        var ringNotice = BlockingForensicsService.CoverageOf(ringHeader[0]);
        ringNotice.Should().NotBeNull();
        var combined = CapNotice(rowsRead, alreadyStored, ringNotice);
        combined.Should().Contain(ringNotice!);
        combined.Should().Contain("500-event cap");
    }
}
