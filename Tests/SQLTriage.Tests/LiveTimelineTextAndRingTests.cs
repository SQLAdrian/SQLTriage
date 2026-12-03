/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-lanes (step 2b), sections 4.4 and 4.5 of meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md: the tick batch's five sets checked by
/// seams (T1 to T5, T11, T14 to T16, acceptance 5: no text reaches a log), and the ring read (C1 to C7, L10). Fixtures are
/// the REAL captures of the 2b batch (<see cref="LiveSampleFixtures"/>); the loop rows run on a manual clock with no server.
/// </summary>
public sealed class LiveTimelineTextAndRingTests : IDisposable
{
    private const string Server = "MSI\\NEW2022";
    private readonly LiveSessionSamplerTests.ManualClock _clock = new();
    private readonly Lines _log = new();
    private readonly LiveSessionSampler _sampler;
    // A 1 ms own cost: the cost budget (4.6) never stretches these loops, so every tick is the 2 s the tests advance.
    private LiveBatch _batch = LiveSampleFixtures.Batch("new2022", 1) with { OwnCost = new LiveOwnCost(1, 0, 1) };
    private readonly ConcurrentQueue<long?> _ringAfter = new();
    private readonly ConcurrentQueue<int> _textCalls = new();
    private Func<IReadOnlyList<LiveStatementKey>, CancellationToken, Task<LiveTextBatch>>? _text;

    public LiveTimelineTextAndRingTests()
    {
        _sampler = new LiveSessionSampler(_log) { Clock = _clock };
        _sampler.ReadBatchForTests = (_, ringAfter, _) =>
        {
            _ringAfter.Enqueue(ringAfter);
            var now = _clock.UtcNow;
            return Task.FromResult(_batch with { ServerUtc = now, ServerLocal = now.AddHours(13) });
        };
        _sampler.ReadTextForTests = (_, keys, ct) =>
        {
            _textCalls.Enqueue(keys.Count);
            return _text != null ? _text(keys, ct)
                : Task.FromResult(new LiveTextBatch(keys.Select(k => new LiveHandleText(k.Handle, TextOf(k))).ToList(), new LiveOwnCost(3, 1, 3)));
        };
    }

    public void Dispose() => _sampler.Dispose();

    private static string TextOf(LiveStatementKey k) => "SELECT secret_" + Convert.ToHexString(k.Handle)[..12] + " FROM t;";

    private sealed class Lines : ILogger<LiveSessionSampler>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // Acceptance 5: the message, every template argument and the exception's whole text are recorded.
            var args = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join("|", kv.Select(p => p.Value?.ToString())) : "";
            All.Enqueue((logLevel, formatter(state, exception) + " ## " + args + " ## " + exception));
        }
    }

    private sealed class Viewer
    {
        public readonly ConcurrentQueue<LiveSample> Got = new();
        public Func<LiveSample, Task>? Then;
        public Task Take(LiveSample s) { Got.Enqueue(s); return Then?.Invoke(s) ?? Task.CompletedTask; }
    }

    private LiveSessionSampler.Subscription Sub(Viewer v, int tick = 2) =>
        _sampler.Subscribe(LiveSampleFixtures.Target(Server), tick, () => true, v.Take);

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited for " + what);
            await Task.Delay(5);
        }
    }

    /// <summary>Waits until the loop sleeps on the clock, then moves the clock one tick.</summary>
    private async Task Tick(int seconds = 2)
    {
        await Until(() => _clock.Pending > 0, "the loop to wait");
        _clock.Advance(TimeSpan.FromSeconds(seconds));
    }

    private static LiveSample Compose(LiveBatch b) => LiveSampleMath.Compose(Server, b, null, 2, DateTime.UtcNow);

    // ── X1: the sets are read by name ──

    /// <summary>
    /// of their result sets, in order. Its keys must be every const string field of LiveSessionSampler whose name ends in
    /// Sql (reflection), so a new batch with no row here fails.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string Sql, string[][] Sets)> Batches = new Dictionary<string, (string, string[][])>
    {
        // Step 4a (lane live-timeline-tiles): sets 5 to 7 (io files, AG rows, volume map) before the own cost. Step 4b: set 8,
        // the chk reads (memory signals, tempdb), before the own cost.
        [nameof(LiveSessionSampler.TickBatchSql)] = (LiveSessionSampler.TickBatchSql, new[] { LiveSessionSampler.ClockColumns, LiveSessionSampler.AppColumns,
            LiveSessionSampler.SessionColumns, LiveSessionSampler.RingColumns, LiveSessionSampler.IoFileColumns, LiveSessionSampler.AgColumns,
            LiveSessionSampler.VolColumns, LiveSessionSampler.ChkColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.TextBatch5Sql)] = (LiveSessionSampler.TextBatch5Sql, new[] { LiveSessionSampler.TextColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.TextBatch50Sql)] = (LiveSessionSampler.TextBatch50Sql, new[] { LiveSessionSampler.TextColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.CardTextSql)] = (LiveSessionSampler.CardTextSql, new[] { LiveSessionSampler.CardStatusColumns, LiveSessionSampler.CardTextColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.CardPlanSql)] = (LiveSessionSampler.CardPlanSql, new[] { LiveSessionSampler.CardStatusColumns, LiveSessionSampler.CardPlanColumns, LiveSessionSampler.OwnCostColumns }),
        // The busiest-statements panel (critic ruling T5's CENSUS, Y-TQ1, Z-TQ1).
        [nameof(LiveSessionSampler.QueryStatsProbeSql)] = (LiveSessionSampler.QueryStatsProbeSql, new[] { LiveSessionSampler.QsProbeColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.QueryStatsSql)] = (LiveSessionSampler.QueryStatsSql, new[] { LiveSessionSampler.QsClockColumns, LiveSessionSampler.QsStatsColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.QueryStatsNoSpillsSql)] = (LiveSessionSampler.QueryStatsNoSpillsSql, new[] { LiveSessionSampler.QsClockColumns, LiveSessionSampler.QsStatsColumns, LiveSessionSampler.OwnCostColumns }),
        [nameof(LiveSessionSampler.QueryStatsDetailSql)] = (LiveSessionSampler.QueryStatsDetailSql, new[] { LiveSessionSampler.QsDetailColumns, LiveSessionSampler.OwnCostColumns }),
    };

    [Fact]
    public void X1_the_batch_table_names_every_batch()
    {
        var consts = typeof(LiveSessionSampler).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Sql", StringComparison.Ordinal)).Select(f => f.Name);
        Assert.Equal(consts.OrderBy(x => x, StringComparer.Ordinal), Batches.Keys.OrderBy(x => x, StringComparer.Ordinal));
    }

    public static IEnumerable<object[]> CapturedFiles()
    {
        // Step 4a (C2-M3, C3-M1): -3 (all not due), dot-1 (`.`, AG rows) and new2022-novad-1 (sqlt_novad) join -1 and -2.
        foreach (var (server, n) in new[] { ("new2022", 1), ("new2022", 2), ("new2022", 3), ("old2017", 1), ("old2017", 2), ("old2017", 3),
                                            ("dot", 1), ("new2022-novad", 1), ("new2022-connectonly", 1) })
            yield return new object[] { $"tick-{server}-{n}", nameof(LiveSessionSampler.TickBatchSql) };
        foreach (var name in new[] { "text-running", "text-ended", "text-permission" })
            yield return new object[] { "card-new2022-" + name, nameof(LiveSessionSampler.CardTextSql) };
        foreach (var name in new[] { "plan-running", "plan-ended", "plan-none", "plan-idle", "plan-permission", "plan-topquery", "plan-topquery-evicted" })
            yield return new object[] { "card-new2022-" + name, nameof(LiveSessionSampler.CardPlanSql) };
        // The busiest-statements panel (T5's CENSUS; builder-tq3's capture of 2026-11-22): NEW2022 every shape, OLD2017 the
        // no-spills shape.
        foreach (var name in new[] { "new2022-probe", "new2022-probe-permission", "old2017-probe" })
            yield return new object[] { "qs-" + name, nameof(LiveSessionSampler.QueryStatsProbeSql) };
        foreach (var name in new[] { "new2022-a", "new2022-b" })
            yield return new object[] { "qs-" + name, nameof(LiveSessionSampler.QueryStatsSql) };
        foreach (var name in new[] { "old2017-a", "old2017-b" })
            yield return new object[] { "qs-" + name, nameof(LiveSessionSampler.QueryStatsNoSpillsSql) };
        yield return new object[] { "qs-new2022-detail", nameof(LiveSessionSampler.QueryStatsDetailSql) };
    }

    [Theory]
    [MemberData(nameof(CapturedFiles))]
    public void X1_every_captured_set_has_the_columns_its_array_names(string file, string batch)
    {
        var sets = file.StartsWith("tick-", StringComparison.Ordinal)
            ? LiveSampleFixtures.Load(file["tick-".Length..file.LastIndexOf('-')], int.Parse(file[(file.LastIndexOf('-') + 1)..], CultureInfo.InvariantCulture)).Sets
            : file.StartsWith("qs-", StringComparison.Ordinal) ? LiveSampleFixtures.LoadQs(file["qs-".Length..]).Sets
            : LiveSampleFixtures.LoadCard(file["card-new2022-".Length..]).Sets;
        var arrays = Batches[batch].Sets;
        Assert.Equal(arrays.Length, sets.Length);
        for (int i = 0; i < arrays.Length; i++)
            Assert.Equal(arrays[i], sets[i].Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void X1_the_batch_text_selects_each_set_in_its_arrays_order()
    {
        // TRIPWIRE over the batch texts (characters, not a parse of T-SQL): the top-level SELECT lists, in order, by alias,
        // for every batch of the table (C3-H3). A top-level SELECT is a line that starts with "SELECT "; a SELECT inside an
        // N'...' literal (the sp_executesql reads) is never at a line start.
        foreach (var (name, (text, expected)) in Batches)
        {
        var selects = text.Split('\n')
            .Select((line, i) => (line, i)).Where(x => x.line.StartsWith("SELECT ", StringComparison.Ordinal)).ToList();
        Assert.True(expected.Length == selects.Count, $"{name}: {selects.Count} top-level SELECTs for {expected.Length} sets");
        for (int s = 0; s < expected.Length; s++)
        {
            var start = text.IndexOf(selects[s].line, StringComparison.Ordinal) + "SELECT ".Length;
            var end = text.IndexOf("FROM", start, StringComparison.Ordinal);
            var semi = text.IndexOf(';', start);
            var list = text[start..(end < 0 || (semi >= 0 && semi < end) ? semi : end)];
            Assert.Equal(expected[s], TopLevel(list).Select(NameOf).ToArray());
        }
        }

        static IEnumerable<string> TopLevel(string list)
        {
            int depth = 0, from = 0;
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == '(') depth++;
                else if (list[i] == ')') depth--;
                else if (list[i] == ',' && depth == 0) { yield return list[from..i].Trim(); from = i + 1; }
            }
            yield return list[from..].Trim();
        }

        static string NameOf(string item)
        {
            var at = item.LastIndexOf(" AS ", StringComparison.Ordinal);
            var name = at >= 0 ? item[(at + 4)..] : item[(item.LastIndexOf('.') + 1)..];
            return name.Trim();
        }
    }

    [Fact]
    public async Task C3_H3_the_text_mapper_checks_its_sets_by_name()
    {
        // Mutation: the check dropped in MapTextAsync (RED).
        var texts = new DataTable();
        texts.Columns.Add("k", typeof(int));
        texts.Columns.Add("text", typeof(string));
        texts.Rows.Add(1, "x");
        var cost = LiveSampleFixtures.Load("new2022", 1).Sets[8].Copy();   // set 9 since step 4b: the own cost
        using (var ok = new DataTableReader(new[] { texts, cost }))
            Assert.Single((await LiveSessionSampler.MapTextAsync(ok, new[] { new byte[] { 1 } }, CancellationToken.None)).Texts);   // positive control
        var swapped = texts.Copy();
        swapped.Columns["k"]!.ColumnName = "tmp";
        swapped.Columns["text"]!.ColumnName = "k";
        swapped.Columns["tmp"]!.ColumnName = "text";
        using var bad = new DataTableReader(new[] { swapped, cost.Copy() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => LiveSessionSampler.MapTextAsync(bad, new[] { new byte[] { 1 } }, CancellationToken.None));
    }

    [Fact]
    public async Task X1_the_mapper_refuses_a_set_whose_columns_are_shifted()
    {
        // Gate round 1 ruling R3: the mapper checks EVERY column name, not only the first, so a set whose columns are
        // shifted (two names swapped) throws rather than mapping one offset into the other by ordinal.
        using (var whole = new DataTableReader(LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1))))
            Assert.NotEmpty((await LiveSessionSampler.MapBatchAsync(whole, null, CancellationToken.None)).Rows);   // positive control
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
        var set3 = sets[2];
        set3.Columns["statement_start_offset"]!.ColumnName = "swap_tmp";
        set3.Columns["statement_end_offset"]!.ColumnName = "statement_start_offset";
        set3.Columns["swap_tmp"]!.ColumnName = "statement_end_offset";
        using var r = new DataTableReader(sets);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LiveSessionSampler.MapBatchAsync(r, null, CancellationToken.None));
    }

    [Fact]
    public void R1_T19_the_connections_read_runs_only_under_an_idle_holder_guard()
    {
        // Gate round 1 ruling R1. TRIPWIRE over the batch text (characters, not a parse of T-SQL): the connections read sits
        // inside the block of an IF EXISTS that finds a sleeping user session holding a transaction. The live proof is
        // LiveSessionSamplerLiveTests.R1_T19_T20_New2022_conn_status_is_0_with_no_idle_holder_and_1_with_one.
        const string guard = "IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions AS s WHERE s.is_user_process = 1 AND s.open_transaction_count > 0 AND s.status = N'sleeping' AND s.session_id <> @@SPID)\nBEGIN\n";
        var text = LiveSessionSampler.TickBatchSql;
        var g = text.IndexOf(guard, StringComparison.Ordinal);
        var read = text.IndexOf("INSERT @conn", StringComparison.Ordinal);
        Assert.True(g >= 0, "the IF EXISTS guard is missing");
        Assert.Equal(read, text.LastIndexOf("INSERT @conn", StringComparison.Ordinal));   // one connections read
        var end = text.IndexOf("\nEND;\n", g, StringComparison.Ordinal);
        Assert.InRange(read, g + guard.Length, end);                                       // inside the guarded block
        Assert.InRange(text.IndexOf("SET @conn_status = 2;", StringComparison.Ordinal), g + guard.Length, end);
        // connections read: exactly one INSERT @tx, inside the block. Mutation: the @tx fill moved out of the guard (RED).
        var tx = text.IndexOf("INSERT @tx", StringComparison.Ordinal);
        Assert.Equal(tx, text.LastIndexOf("INSERT @tx", StringComparison.Ordinal));
        Assert.InRange(tx, read, end);
        // T19: no idle holder: conn_status 0, nothing read; the ticks stay Data and no session takes a last-batch key.
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        sets[0].Rows[0]["conn_status"] = 0;
        foreach (DataRow row in sets[2].Rows) row["most_recent_sql_handle"] = DBNull.Value;
        var s = Compose(LiveSampleFixtures.Batch(sets));
        Assert.Equal(LiveSampleKind.Data, s.Kind);
        Assert.Equal(LiveReadStatus.NotAsked, s.ConnectionsStatus);
        Assert.DoesNotContain(s.Rows, r => r.Statement is { IsMostRecentBatch: true });
        // T20 (one holder: conn_status 1, its key present) is T7_T18 below, on the capture that had one.
    }

    // ── keys ──

    [Fact]
    public void T_key_equality_is_over_the_handle_bytes_and_offsets()
    {
        var a = new LiveStatementKey(new byte[] { 2, 0, 0, 7 }, 10, 40, false);
        var b = new LiveStatementKey(new byte[] { 2, 0, 0, 7 }, 10, 40, false);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, b with { StartOffset = 12 });
        Assert.NotEqual(a, b with { EndOffset = -1 });
        Assert.NotEqual(a, b with { IsMostRecentBatch = true });
        Assert.NotEqual(a, new LiveStatementKey(new byte[] { 2, 0, 0, 8 }, 10, 40, false));
        Assert.False(LiveStatementKey.IsUsable(null));
        Assert.False(LiveStatementKey.IsUsable(Array.Empty<byte>()));
        Assert.False(LiveStatementKey.IsUsable(new byte[44]));
        Assert.True(LiveStatementKey.IsUsable(new byte[] { 0, 1 }));
    }

    [Fact]
    public void T6_T10_the_cut_follows_the_offsets_and_the_cap()
    {
        const string text = "ABCDEFGHIJ";   // nvarchar: 2 bytes a character
        Assert.Equal("CDEFGHIJ", LiveSampleMath.CutStatement(text, 4, -1));            // end -1: to the end
        Assert.Equal("CDE", LiveSampleMath.CutStatement(text, 4, 8));                  // (8 - 4) / 2 + 1 = 3 characters
        Assert.Equal(text, LiveSampleMath.CutStatement(text, 8, 4));                   // end < start: the whole text (F21)
        Assert.Equal("", LiveSampleMath.CutStatement(text, 40, -1));                   // start beyond the text
        Assert.Equal("", LiveSampleMath.CutStatement(text, 40, 60));
        Assert.Equal("IJ", LiveSampleMath.CutStatement(text, 16, 400));                // an end past the text stops at it
        var longText = new string('x', 9_000);
        Assert.Equal(LiveSampleMath.TextMaxChars, LiveSampleMath.CutStatement(longText, 0, -1).Length);   // T10
    }

    [Fact]
    public void T7_T18_a_session_with_no_request_takes_its_last_batch_only_when_it_holds_a_transaction()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var s = Compose(LiveSampleFixtures.Batch(c.Sets));
        var head = s.Rows.Single(r => r.Session.SessionId == c.Ids["head"]);
        Assert.Null(head.Request);
        Assert.NotNull(head.Statement);
        Assert.True(head.Statement!.IsMostRecentBatch);
        Assert.Equal((0, -1), (head.Statement.StartOffset, head.Statement.EndOffset));
        var holder = s.Rows.Single(r => r.Session.SessionId == c.Ids["applockHolder"]);   // W7: no transaction (Y1's filter)
        Assert.Null(holder.Request);
        Assert.Null(holder.Statement);
        Assert.Equal(LiveReadStatus.Read, s.ConnectionsStatus);
    }

    [Fact]
    public void T8_a_MARS_session_has_one_key_from_its_chosen_request()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        Assert.Equal(2, LiveSampleFixtures.RowsOf(c.Sets, c.Ids["mars"]).Count());
        var row = Compose(LiveSampleFixtures.Batch(c.Sets)).Rows.Single(r => r.Session.SessionId == c.Ids["mars"]);
        Assert.NotNull(row.Statement);
        Assert.False(row.Statement!.IsMostRecentBatch);
        var chosen = LiveSampleFixtures.RowsOf(c.Sets, c.Ids["mars"])
            .Single(r => Convert.ToInt32(r["request_id"], CultureInfo.InvariantCulture) == row.Request!.RequestId);
        Assert.Equal((byte[])chosen["sql_handle"], row.Statement.Handle);
        Assert.All(row.OtherRequests!, o => Assert.IsType<LiveRequestCounters>(o));   // OtherRequests carry no key
    }

    [Fact]
    public void T12_T13_T17_no_handle_gives_no_key()
    {
        var c = LiveSampleFixtures.Load("new2022", 1);
        var sets = LiveSampleFixtures.Copy(c);
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c.Ids["burner"])) r["sql_handle"] = DBNull.Value;          // T12
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c.Ids["parallel"])) r["sql_handle"] = new byte[44];       // T12, zeros
        foreach (var r in LiveSampleFixtures.RowsOf(sets, c.Ids["head"])) r["most_recent_sql_handle"] = DBNull.Value; // T13
        var s = Compose(LiveSampleFixtures.Batch(sets));
        Assert.Null(s.Rows.Single(r => r.Session.SessionId == c.Ids["burner"]).Statement);
        Assert.Null(s.Rows.Single(r => r.Session.SessionId == c.Ids["parallel"]).Statement);
        Assert.Null(s.Rows.Single(r => r.Session.SessionId == c.Ids["head"]).Statement);
        // T17: the connections read refused (Y1): conn_status 2 and no most_recent_sql_handle; the ticks stay Data.
        sets[0].Rows[0]["conn_status"] = 2;
        var t = Compose(LiveSampleFixtures.Batch(sets));
        Assert.Equal(LiveSampleKind.Data, t.Kind);
        Assert.Equal(LiveReadStatus.Failed, t.ConnectionsStatus);
    }

    // ── ring (4.5) ──

    [Fact]
    public void C1_C2_the_ring_is_read_first_then_once_a_minute()
    {
        var t0 = new DateTime(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(-1L, LiveSampleMath.RingAfterFor(null, null, -1));                         // C1: never read
        Assert.Equal(-1L, LiveSampleMath.RingAfterFor(t0, null, -1));
        Assert.Null(LiveSampleMath.RingAfterFor(t0.AddSeconds(30), t0, 500));                   // C2: 30 s: no read
        Assert.Null(LiveSampleMath.RingAfterFor(t0.AddSeconds(59.9), t0, 500));
        Assert.Equal(500L, LiveSampleMath.RingAfterFor(t0.AddSeconds(60), t0, 500));           // 60 s: read after 500
    }

    [Fact]
    public void L10_C5_the_first_read_gives_a_point_per_record_on_the_server_clock()
    {
        var b = LiveSampleFixtures.Batch("new2022", 1);
        Assert.Equal(LiveReadStatus.Read, b.RingStatus);
        var s = Compose(b);
        Assert.NotNull(s.MachineCpu);
        Assert.Equal(b.RingRecords!.Count, s.MachineCpu!.Count);
        Assert.InRange(s.MachineCpu.Count, 1, 15);
        Assert.True(s.MachineCpu.Zip(s.MachineCpu.Skip(1)).All(p => p.First.ServerUtc < p.Second.ServerUtc));
        Assert.All(s.MachineCpu, m => { Assert.True(m.ServerUtc <= b.ServerUtc); Assert.NotNull(m.IdlePercent); });
        var linux = Compose(b with { IsLinux = true });
        Assert.All(linux.MachineCpu!, m => Assert.Null(m.IdlePercent));   // Linux: no whole-machine line
        Assert.Null(Compose(LiveSampleFixtures.Batch("new2022", 2)).MachineCpu);   // NULL @ring_after: not asked
    }

    [Fact]
    public void C3_C6_C7_a_refused_an_empty_and_an_unasked_read()
    {
        var sets = LiveSampleFixtures.Copy(LiveSampleFixtures.Load("new2022", 1));
        sets[3].Rows.Clear();
        var empty = Compose(LiveSampleFixtures.Batch(sets));
        Assert.NotNull(empty.MachineCpu);          // C6: read, no new record
        Assert.Empty(empty.MachineCpu!);
        sets[0].Rows[0]["ring_status"] = 2;        // C3
        var refused = Compose(LiveSampleFixtures.Batch(sets));
        Assert.Equal(LiveReadStatus.Failed, refused.RingStatus);
        Assert.Null(refused.MachineCpu);
        Assert.NotEmpty(refused.Rows);
        LiveSampleFixtures.NotDue(sets);           // C7: ms_ticks NULL, the read did not run (C3-M1: the one not-due fake)
        sets[0].Rows[0]["ms_ticks"] = DBNull.Value;
        var unasked = Compose(LiveSampleFixtures.Batch(sets));
        Assert.Equal(LiveReadStatus.NotAsked, unasked.RingStatus);
        Assert.Null(unasked.MachineCpu);
    }

    [Fact]
    public async Task C1_C2_C4_the_loop_passes_minus_1_then_null_then_the_newest_timestamp()
    {
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        for (int i = 0; i < 32; i++) await Tick();
        await Until(() => v.Got.Count == 33, "sample 33");
        var passed = _ringAfter.ToArray();
        var max = _batch.RingRecords!.Max(r => r.Timestamp);
        Assert.Equal(-1L, passed[0]);                                        // C1
        // C2: the batch at 62 s is the first whose newest Data sample (60 s) is a minute past the read at 0 s.
        Assert.All(passed.Skip(1).Take(30), p => Assert.Null(p));
        Assert.Equal(max, passed[31]);                                       // the newest timestamp the first read returned
    }

    [Fact]
    public async Task C6_a_ring_read_that_returns_no_record_keeps_the_newest_timestamp_for_the_next_read()
    {
        // Gate round 1 ruling R4 (row C6): the first read returns the capture's records; every later read returns none.
        var max = _batch.RingRecords!.Max(r => r.Timestamp);
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        _batch = _batch with { RingRecords = Array.Empty<(long Timestamp, string? Record)>() };
        for (int i = 0; i < 64; i++) await Tick();
        await Until(() => v.Got.Count == 65, "sample 65");
        var passed = _ringAfter.ToArray();
        Assert.Equal(-1L, passed[0]);
        var asked = passed.Skip(1).Where(p => p != null).ToList();
        Assert.True(asked.Count >= 2, $"reads after the first: {asked.Count}");          // at 62 s (no record) and at 124 s
        Assert.All(asked, p => Assert.Equal(max, p));                                     // never back to -1 (15 minutes)
    }

    [Fact]
    public void C4_T18_the_ring_read_starts_again_after_a_restart_and_the_connections_read_keeps_holders_only()
    {
        // Gate round 1 ruling R4. TRIPWIRE over the batch text (characters, not a parse of T-SQL), as X10 pins the text
        // batch. C4: a @ring_after above ms_ticks (the server restarted) reads the last 15 minutes. T18: the connections read
        // keeps only sessions with an open transaction (W7's head blocker with none takes no key). Live: gate round 1
        // (gate/rest/c4/NEW2022/c4.txt, OLD2017/c4.txt).
        var lines = LiveSessionSampler.TickBatchSql.Split('\n');
        var ring = lines.Single(l => l.Contains("INSERT @ring", StringComparison.Ordinal));
        Assert.Contains("[timestamp] > CASE WHEN @a < 0 OR @a > @t THEN @t - 900000 ELSE @a END;", ring, StringComparison.Ordinal);
        var conn = lines.Single(l => l.Contains("INSERT @conn", StringComparison.Ordinal));
        Assert.Contains("WHERE c.net_transport <> N''Session'' AND s.is_user_process = 1 AND s.open_transaction_count > 0;", conn, StringComparison.Ordinal);
    }

    // ── text cache through the loop (4.4) ──

    [Fact]
    public async Task T1_T2_text_is_fetched_once_before_the_sample_is_published()
    {
        (string? Got, string Want)[] seenAtDelivery = Array.Empty<(string?, string)>();
        var v = new Viewer();
        // Viewer.Take enqueues to Got BEFORE it calls Then, so waiting on Got.Count alone can read seenAtDelivery before
        // Then has set it (a race seen under load, lane update-script-uses-zip-beside-it lane-check-1). Wait on Then itself.
        var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        v.Then = s =>
        {
            if (v.Got.Count == 1)
            {
                seenAtDelivery = s.Rows.Where(r => r.Statement != null)
                    .Select(r => (_sampler.GetText(Server, r.Statement!), LiveSampleMath.CutStatement(TextOf(r.Statement!), r.Statement!.StartOffset, r.Statement.EndOffset)))
                    .ToArray();
                delivered.TrySetResult(true);
            }
            return Task.CompletedTask;
        };
        using var sub = Sub(v);
        await Until(() => delivered.Task.IsCompleted, "sample 1");
        Assert.NotEmpty(seenAtDelivery);
        Assert.All(seenAtDelivery, t => Assert.Equal(t.Want, t.Got));   // T1: cut by the key's offsets, there at once
        Assert.NotNull(v.Got.First().TextCost);
        for (int i = 0; i < 10; i++) await Tick();
        await Until(() => v.Got.Count == 11, "sample 11");
        Assert.Single(_textCalls);                                             // T2: no further text batch
        Assert.All(v.Got.Skip(1), s => Assert.Null(s.TextCost));
    }

    [Fact]
    public async Task T3_sixty_new_keys_are_fetched_fifty_then_ten()
    {
        var template = _batch.Rows.First(r => r.RequestId != null && LiveStatementKey.IsUsable(r.SqlHandle));
        _batch = _batch with
        {
            Rows = Enumerable.Range(0, 60).Select(i => template with
            {
                SessionId = 500 + i, BlockingSessionId = 0, RequestStatus = "running",
                SqlHandle = Enumerable.Repeat((byte)(i + 1), 44).ToArray(),
            }).ToList(),
        };
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        await Tick();
        await Until(() => v.Got.Count == 2, "sample 2");
        await Tick();
        await Until(() => v.Got.Count == 3, "sample 3");
        Assert.Equal(new[] { 50, 10 }, _textCalls.ToArray());
    }

    [Fact]
    public async Task T4_a_handle_with_no_text_is_stored_once_and_not_fetched_again()
    {
        _text = (keys, _) => Task.FromResult(new LiveTextBatch(keys.Select(k => new LiveHandleText(k.Handle, null)).ToList(), new LiveOwnCost(1, 0, 1)));
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        var key = v.Got.First().Rows.First(r => r.Statement != null).Statement!;
        Assert.Equal(LiveTextCache.NoLongerCachedText, _sampler.GetText(Server, key));
        await Tick();
        await Until(() => v.Got.Count == 2, "sample 2");
        Assert.Single(_textCalls);
    }

    [Fact]
    public async Task T5_T16_acceptance_5_a_failing_text_batch_is_tried_three_times_logs_its_type_once_and_no_text()
    {
        _text = (keys, _) => throw new InvalidOperationException(TextOf(keys[0]));   // a message that holds text
        var v = new Viewer();
        v.Then = _ => throw new ApplicationException("viewer failed on SELECT secret_viewer");   // X5: a throwing subscriber
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        for (int i = 0; i < 4; i++) await Tick();
        await Until(() => v.Got.Count == 5, "sample 5");
        Assert.Equal(3, _textCalls.Count);                                     // tried 3 times, then "text not read"
        var key = v.Got.First().Rows.First(r => r.Statement != null).Statement!;
        Assert.Equal(LiveTextCache.NotReadText, _sampler.GetText(Server, key));
        Assert.All(v.Got, x => Assert.Equal(LiveSampleKind.Data, x.Kind));   // a failed text batch never stops a sample
        var warnings = _log.All.Where(l => l.Level == LogLevel.Warning && l.Text.Contains("statement text", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Contains("InvalidOperationException", warnings[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.All, l => l.Text.Contains("secret_", StringComparison.Ordinal) && !l.Text.Contains("secret_viewer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task X5_a_throw_inside_the_cut_logs_its_type_only()
    {
        _sampler.CutForTests = (text, _) => throw new FormatException("cut failed on " + text);
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        Assert.Equal(LiveSampleKind.Data, v.Got.First().Kind);
        Assert.Null(v.Got.First().TextCost);
        Assert.Contains(_log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("FormatException", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.All, l => l.Text.Contains("secret_", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Error);       // nothing reached the loop's catch-all
    }

    [Fact]
    public async Task T11_T14_the_last_viewer_leaving_drops_the_text_and_a_cancelled_text_batch_counts_no_failure()
    {
        var hold = new TaskCompletionSource<LiveTextBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _text = (_, ct) => { inFlight.TrySetResult(); ct.Register(() => hold.TrySetCanceled(ct)); return hold.Task; };
        var v = new Viewer();
        var s = Sub(v);
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));
        s.Dispose();                                                         // T14: cancelled during the text batch
        await Task.Delay(100);
        Assert.Empty(v.Got);                                                 // no sample
        Assert.DoesNotContain(_log.All, l => l.Level >= LogLevel.Warning);   // no failure, no warning
        var key = _batch.Rows.Where(r => LiveStatementKey.IsUsable(r.SqlHandle)).Select(r => new LiveStatementKey(r.SqlHandle!, r.StatementStartOffset, r.StatementEndOffset, false)).First();
        Assert.Null(_sampler.GetText(Server, key));                          // T11: nothing kept for that server
    }

    [Fact]
    public async Task T15_a_text_batch_with_no_own_cost_row_leaves_TextCost_null()
    {
        _text = (keys, _) => Task.FromResult(new LiveTextBatch(keys.Select(k => new LiveHandleText(k.Handle, TextOf(k))).ToList(), null));
        var v = new Viewer();
        using var s = Sub(v);
        await Until(() => v.Got.Count == 1, "sample 1");
        Assert.Null(v.Got.First().TextCost);
        Assert.NotNull(v.Got.First().OwnCost);
    }

    [Fact]
    public void T9_the_text_cache_keeps_its_cap_and_drops_the_least_recently_seen()
    {
        var cache = new LiveTextCache(capBytes: 10 * LiveTextCache.BytesOf(new string('x', 100)));
        var keys = Enumerable.Range(0, 12).Select(i => new LiveStatementKey(new[] { (byte)(i + 1) }, 0, -1, false)).ToList();
        for (int i = 0; i < 10; i++) cache.Store(keys[i], new string('x', 100));
        cache.Seen(new[] { keys[0] });                                       // key 0 is the most recently seen now
        cache.Store(keys[10], new string('x', 100));
        Assert.NotNull(cache.Get(keys[0]));
        Assert.Null(cache.Get(keys[1]));                                     // the least recently seen left
        Assert.True(cache.EstimatedBytes <= 10 * LiveTextCache.BytesOf(new string('x', 100)));
        Assert.Empty(cache.Wanted(new[] { keys[0], keys[10] }, 50));
        Assert.Equal(new[] { keys[1], keys[11] }, cache.Wanted(new[] { keys[1], keys[1], keys[11] }, 50));
        Assert.Single(cache.Wanted(new[] { keys[1], keys[11] }, 1));
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.EstimatedBytes);
    }
}
