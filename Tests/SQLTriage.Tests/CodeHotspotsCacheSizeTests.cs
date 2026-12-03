/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;
// SQLTriage.Data also declares a LogLevel; the logger here is Microsoft.Extensions.Logging's.
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane hotspots-cache-db-size (2026-10-21): the Code Hotspots cache file stays small and gives disk back. Guards
/// INV-B1 (two snapshots per server, same transaction as the insert), INV-B3 (free-page reserve and release through
/// <see cref="SqliteIncrementalVacuum"/>), INV-B4 (auto_vacuum=INCREMENTAL read back on a REAL SQLCipher file) and
/// INV-B5 (a non-incremental file is replaced at construction; a held one is kept with one warning). Unit tests on temp
/// files through the test-seam constructor; no SQL Server.
///
/// <para><b>Sizes.</b> Every size assertion uses <c>page_count</c> (logical pages, which in WAL mode lead the on-disk
/// size until a checkpoint) times <c>page_size</c>, never the file length. The ceiling asserted by
/// <see cref="Twenty_writes_keep_two_snapshots_per_server_and_stay_under_the_ceiling"/>: page_count stays at or under
/// <c>emptyUsed + 3 x servers x pagesPerSnapshot + 32</c>, i.e. the pages of three snapshots per server plus a fixed
/// overhead of 32 pages (128 KiB at 4 KiB pages), where pagesPerSnapshot is measured from the same file after each write.</para>
/// </summary>
public sealed class CodeHotspotsCacheSizeTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly List<string> _paths = new();
    private readonly List<IDisposable> _disposables = new();

    public CodeHotspotsCacheSizeTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
        SqliteConnection.ClearAllPools();
        foreach (var p in _paths)
            foreach (var f in new[] { p, p + "-wal", p + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private string NewPath(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"hotspots-size-{tag}-{Guid.NewGuid():N}.db");
        _paths.Add(p);
        return p;
    }

    /// <summary>The service's own connection string, so these reads share its pool.</summary>
    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";

    private static long Long(string path, string sql)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? -1 : Convert.ToInt64(v);
    }

    private static void Exec(string path, string sql)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private sealed record Shape(long PageCount, long Freelist, long PageSize, long Used, long Snapshots, long Rows);

    private static Shape Measure(string path)
    {
        var pc = Long(path, "PRAGMA page_count;");
        var fl = Long(path, "PRAGMA freelist_count;");
        return new Shape(pc, fl, Long(path, "PRAGMA page_size;"), pc - fl,
            Long(path, "SELECT COUNT(*) FROM (SELECT DISTINCT server, captured_at FROM snapshots);"),
            Long(path, "SELECT COUNT(*) FROM snapshots;"));
    }

    private static long DistinctFor(string path, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT captured_at) FROM snapshots WHERE server = $s;";
        cmd.Parameters.AddWithValue("$s", server);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static List<string> Dump(string path, string server)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT captured_at, sql_handle_hex, statement_start_offset, db_key, execution_count,
                                   total_worker_time_us, total_logical_reads, total_logical_writes
                            FROM snapshots WHERE server = $s ORDER BY captured_at, sql_handle_hex, statement_start_offset;";
        cmd.Parameters.AddWithValue("$s", server);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return list;
    }

    /// <summary>n rows with stable keys per index i (so deltas line up across snapshots); counters grow with k.</summary>
    private static List<CodeHotspotsCacheService.TestSnapshotRow> Rows(int n, int k = 0, int keySalt = 0) =>
        Enumerable.Range(0, n).Select(i => new CodeHotspotsCacheService.TestSnapshotRow(
            SqlHandleHex: "0x0200000" + (i * 7919 + keySalt).ToString("X8") + new string('A', 78),
            StatementStartOffset: i % 50 * 100, StatementEndOffset: i % 50 * 100 + 400,
            DbId: 5 + i % 20, DbName: "db" + (i % 20), ObjectId: i % 3 == 0 ? (int?)null : 1000 + i % 500,
            SchemaQualified: i % 3 == 0 ? null : "dbo.proc_" + (i % 500),
            SnippetFirst200: ("SELECT col_" + i + " FROM dbo.t WHERE id = @p AND x = " + i + " ").PadRight(200, 'z')[..200],
            ExecutionCount: 1000 + i + (long)k * (i + 1), TotalWorkerTimeUs: 50000 + i + (long)k * 1000 * (i + 1),
            TotalLogicalReads: 900 + i + (long)k * (i % 7 + 1), TotalLogicalWrites: i % 7 + k))
        .ToList();

    private CodeHotspotsCacheService Svc(string path, ILogger<CodeHotspotsCacheService>? log = null)
    {
        var s = new CodeHotspotsCacheService(log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeHotspotsCacheService>.Instance, path);
        _disposables.Add(s);
        return s;
    }

    /// <summary>A file at auto_vacuum NONE (as every file before this lane), in WAL mode, holding real rows well above
    /// <see cref="CodeHotspotsCacheService.NearEmptyMaxPages"/>, made through the same SQLCipher opener. Since lane
    /// bundle-history-stores-honest a fresh file is born INCREMENTAL (D1), so this first makes it really NONE
    /// (critic C3: <c>PRAGMA auto_vacuum=NONE; VACUUM;</c>).</summary>
    private static void MakeBigNoneFile(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA auto_vacuum=NONE; VACUUM; PRAGMA journal_mode=WAL; CREATE TABLE junk (b BLOB); "
                          + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 400) "
                          + "INSERT INTO junk SELECT randomblob(4000) FROM n;";
        cmd.ExecuteNonQuery();
    }

    private sealed class ListLogger : ILogger<CodeHotspotsCacheService>
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static void Prune(CodeHotspotsCacheService svc) =>
        typeof(CodeHotspotsCacheService).GetMethod("PruneOld", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(svc, null);

    // ── INV-B4 ───────────────────────────────────────────────────────────

    /// <summary>Replaces the base's Premise_pragma_alone_cannot_set_auto_vacuum_on_an_OpenEncrypted_file, RETIRED ON
    /// PURPOSE (lane bundle-history-stores-honest, critic C3): the key check now sets auto_vacuum=INCREMENTAL on a file
    /// with no schema object before it creates _sqlcipher_init (D1), so a fresh file is born 2 with no store pragma and
    /// no VACUUM.</summary>
    [Fact]
    public void A_fresh_file_through_OpenEncrypted_is_born_incremental()
    {
        var path = NewPath("born");
        Exec(path, "PRAGMA journal_mode=WAL;");
        Long(path, "SELECT COUNT(*) FROM sqlite_master WHERE name = '_sqlcipher_init';").Should().Be(1);
        var mode = Long(path, "PRAGMA auto_vacuum;");
        _out.WriteLine($"fresh file through OpenEncrypted, no store pragma: auto_vacuum={mode}");
        mode.Should().Be(2, "D1: the key check sets INCREMENTAL before the first table");
    }

    [Fact]
    public void A_fresh_file_reads_back_auto_vacuum_incremental()
    {
        var path = NewPath("fresh");
        var svc = Svc(path);
        Long(path, "PRAGMA auto_vacuum;").Should().Be(2, "INV-B4: read back on a real SQLCipher file");
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode;";
            ((string)cmd.ExecuteScalar()!).Should().BeEquivalentTo("wal");
        }
        svc.InsertTestSnapshot("SRV", 1000, Rows(50));
        svc.InsertTestSnapshot("SRV", 2000, Rows(50, 1));
        Long(path, "PRAGMA auto_vacuum;").Should().Be(2);
        var m = Measure(path);
        _out.WriteLine($"fresh: page_count={m.PageCount} freelist={m.Freelist} page_size={m.PageSize}");
    }

    // ── INV-B5 ───────────────────────────────────────────────────────────

    [Fact]
    public void A_big_auto_vacuum_none_file_is_replaced_on_construction()
    {
        var emptyPath = NewPath("empty");
        Svc(emptyPath);
        var emptyPages = Long(emptyPath, "PRAGMA page_count;");

        var path = NewPath("bignone");
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path))) MakeBigNoneFile(c);   // pooled: the ctor must release it
        var beforeMode = Long(path, "PRAGMA auto_vacuum;");
        var beforePages = Long(path, "PRAGMA page_count;");
        beforeMode.Should().Be(0);
        beforePages.Should().BeGreaterThan(CodeHotspotsCacheService.NearEmptyMaxPages * 4);

        var log = new ListLogger();
        var svc = Svc(path, log);

        var afterPages = Long(path, "PRAGMA page_count;");
        _out.WriteLine($"replace: before {beforePages} pages (auto_vacuum {beforeMode}); after {afterPages} pages; empty file {emptyPages} pages");
        Long(path, "PRAGMA auto_vacuum;").Should().Be(2);
        Long(path, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'junk';").Should().Be(0, "the old file was replaced, not vacuumed");
        afterPages.Should().Be(emptyPages, "the replaced file is the empty size");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);

        svc.InsertTestSnapshot("SRV", 1000, Rows(20));
        svc.InsertTestSnapshot("SRV", 2000, Rows(20, 1));
        svc.HasDelta("SRV").Should().BeTrue();
    }

    [Fact]
    public void A_held_file_is_kept_with_one_warning_and_still_bounded()
    {
        var path = NewPath("held");
        // Another process's view of the file: its own non-pooled connection, one SELECT run, left open.
        using var holder = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Pooling=False");
        MakeBigNoneFile(holder);
        using (var sel = holder.CreateCommand())
        {
            sel.CommandText = "SELECT COUNT(*) FROM junk;";
            Convert.ToInt64(sel.ExecuteScalar()).Should().Be(400);
        }
        var beforePages = Long(path, "PRAGMA page_count;");
        var pageSize = Long(path, "PRAGMA page_size;");
        (beforePages * pageSize).Should().BeGreaterThan(new FileInfo(path).Length,
            "precondition: in this WAL file the logical size leads the .db length, so the two are told apart");

        var log = new ListLogger();
        var act = () => Svc(path, log);
        var svc = act.Should().NotThrow().Subject;

        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        foreach (var w in log.Entries) _out.WriteLine($"{w.Level}: {w.Message}");
        warnings.Should().HaveCount(1);
        warnings[0].Message.Should().Contain(path).And.Contain("held open");
        // F5: the warning gives the LOGICAL size (page_count x page_size), which in WAL mode leads the .db file length.
        var logical = (beforePages * pageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
        warnings[0].Message.Should().Contain($"({logical} bytes: {beforePages} pages of {pageSize};",
            "the held-file warning reports page_count x page_size, not only the file length");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        File.Exists(path).Should().BeTrue();
        File.Exists(path + "-wal").Should().BeTrue();
        File.Exists(path + "-shm").Should().BeTrue();
        Long(path, "PRAGMA auto_vacuum;").Should().Be(0, "the held file is never VACUUMed (INV-B5)");
        Long(path, "SELECT COUNT(*) FROM junk;").Should().Be(400);
        Long(path, "PRAGMA page_count;").Should().BeGreaterThanOrEqualTo(beforePages);

        for (int k = 0; k < 4; k++)
            svc.InsertTestSnapshot("SRV", 1000 * (k + 1), Rows(30, k));
        DistinctFor(path, "SRV").Should().Be(2, "INV-B1 still bounds the rows on the kept file");
        svc.HasDelta("SRV").Should().BeTrue();
        svc.ComputeDeltaDatabases("SRV").Should().NotBeEmpty();
    }

    // ── INV-B1 + INV-B3 ──────────────────────────────────────────────────

    [Fact]
    public void Twenty_writes_keep_two_snapshots_per_server_and_stay_under_the_ceiling()
    {
        const int rowsPerSnapshot = 400, servers = 2;
        var path = NewPath("twenty");
        var svc = Svc(path);
        var empty = Measure(path);
        double firstPerSnap = 0, lastPerSnap = 0;
        for (int k = 0; k < 20; k++)
        {
            foreach (var server in new[] { "A", "B" })
            {
                svc.InsertTestSnapshot(server, 1_000 + 1_000L * k, Rows(rowsPerSnapshot, k));
                DistinctFor(path, server).Should().BeLessThanOrEqualTo(2, $"INV-B1 after write {k} of {server}");
                var m = Measure(path);
                double perSnap = (double)(m.Used - empty.Used) / m.Snapshots;
                var ceiling = empty.Used + 3 * servers * perSnap + 32;
                ReadReserve(path, out var reserve);
                _out.WriteLine($"k={k} {server}: page_count={m.PageCount} freelist={m.Freelist} used={m.Used} snapshots={m.Snapshots} reserve={reserve} perSnapshot={perSnap:F1} ceiling={ceiling:F0} bytes={m.PageCount * m.PageSize}");
                m.PageCount.Should().BeLessThanOrEqualTo((long)Math.Ceiling(ceiling), $"ceiling after write {k} of {server}");
                if (k == 2 && server == "B") firstPerSnap = perSnap;
                lastPerSnap = perSnap;
            }
        }
        DistinctFor(path, "A").Should().Be(2);
        DistinctFor(path, "B").Should().Be(2);
        Measure(path).Rows.Should().Be(rowsPerSnapshot * 2 * servers);
        lastPerSnap.Should().BeLessThanOrEqualTo(firstPerSnap * 1.5, "pages per snapshot do not creep at steady state");
        _out.WriteLine($"bytes per row ~ {lastPerSnap * empty.PageSize / rowsPerSnapshot:F0}");
    }

    private static void ReadReserve(string path, out long reserve)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        reserve = CodeHotspotsCacheService.ReadFreePageState(c).Reserve;
    }

    [Fact]
    public void Shrink_reaches_the_small_ceiling_within_two_writes()
    {
        const int big = 2000, small = 100;
        // The small size's ceiling, measured on its own file: three small snapshots plus 32 pages.
        var refPath = NewPath("smallref");
        var refSvc = Svc(refPath);
        var refEmpty = Measure(refPath);
        refSvc.InsertTestSnapshot("S", 1, Rows(small));
        refSvc.InsertTestSnapshot("S", 2, Rows(small, 1));
        var refM = Measure(refPath);
        double perSmall = (refM.Used - refEmpty.Used) / 2.0;
        long smallCeiling = (long)Math.Ceiling(refEmpty.Used + 3 * perSmall + 32);

        var path = NewPath("shrink");
        var svc = Svc(path);
        for (int k = 0; k < 10; k++) svc.InsertTestSnapshot("S", 1_000L * (k + 1), Rows(big, k));
        var bigM = Measure(path);
        _out.WriteLine($"after 10 big: page_count={bigM.PageCount} freelist={bigM.Freelist}; small ceiling={smallCeiling} (perSmall {perSmall:F1})");
        bigM.PageCount.Should().BeGreaterThan(smallCeiling * 3, "precondition: the big phase is far above the small ceiling");

        var pages = new List<long>();
        for (int k = 0; k < 3; k++)
        {
            svc.InsertTestSnapshot("S", 20_000L + k, Rows(small, k));
            var m = Measure(path);
            pages.Add(m.PageCount);
            // F1: the reserve is pinned to ONE snapshot's share of the used pages (+8), computed here from the file's own
            // numbers, not through ReadFreePageState. From the second small write on, both kept snapshots are small (equal
            // row counts) and the big snapshot's freed pages far exceed the reserve, so the release trims to it exactly.
            long oneSnapshotReserve = (long)Math.Ceiling((double)m.Used * small / m.Rows) + 8;
            _out.WriteLine($"small write {k + 1}: page_count={m.PageCount} freelist={m.Freelist} used={m.Used} rows={m.Rows} oneSnapshotReserve={oneSnapshotReserve} perSmall={perSmall:F1}");
            if (k >= 1)
            {
                m.Rows.Should().Be(2 * small);
                m.Freelist.Should().BeLessThanOrEqualTo(oneSnapshotReserve,
                    $"INV-B3 keeps about one snapshot of free pages (+8), not more (small write {k + 1})");
            }
        }
        pages[1].Should().BeLessThanOrEqualTo(smallCeiling, "within two writes the file is at the small ceiling");
        pages[2].Should().BeLessThanOrEqualTo(smallCeiling);
        DistinctFor(path, "S").Should().Be(2);
    }

    [Fact]
    public void Age_prune_of_a_stale_server_shrinks_the_file()
    {
        var path = NewPath("age");
        var svc = Svc(path);
        var stale = DateTimeOffset.UtcNow.AddHours(-40).ToUnixTimeMilliseconds();   // past the 36 h retention (lane collector-cadence-and-report, C2r; was 30 h past 24 h)
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        svc.InsertTestSnapshot("STALE", stale, Rows(1500, 0, 1));
        svc.InsertTestSnapshot("STALE", stale + 1000, Rows(1500, 1, 1));
        svc.InsertTestSnapshot("LIVE", now - 1000, Rows(50));
        svc.InsertTestSnapshot("LIVE", now, Rows(50, 1));
        var before = Measure(path);

        Prune(svc);

        var after = Measure(path);
        _out.WriteLine($"age prune: before page_count={before.PageCount} freelist={before.Freelist}; after page_count={after.PageCount} freelist={after.Freelist}");
        DistinctFor(path, "STALE").Should().Be(0);
        DistinctFor(path, "LIVE").Should().Be(2);
        after.Freelist.Should().Be(0, "the age prune releases every free page");
        after.PageCount.Should().BeLessThan(before.PageCount / 4);
    }

    [Fact]
    public void Same_captured_at_builds_one_snapshot_and_an_older_clock_write_is_dropped()
    {
        var path = NewPath("same");
        var svc = Svc(path);
        void Row(string server, long at, string handle, long execs) =>
            svc.InsertTestRow(server, at, handle, 0, 5, "appdb", 1, "dbo.P", "x", execs, execs * 10, execs, 0);

        Row("OTHER", 500, "Z", 1);
        Row("S", 1000, "A", 1);
        Row("S", 1000, "B", 1);
        Dump(path, "S").Should().HaveCount(2, "a second call at the same captured_at must not delete the first's rows");
        Row("S", 2000, "A", 2);
        Row("S", 2000, "B", 2);
        Dump(path, "S").Should().HaveCount(4);
        Row("S", 3000, "A", 3);
        DistinctFor(path, "S").Should().Be(2);
        Row("S", 3000, "B", 3);
        var s = Dump(path, "S");
        s.Should().HaveCount(4);
        s.Should().OnlyContain(x => x.StartsWith("2000|") || x.StartsWith("3000|"));
        Dump(path, "OTHER").Should().ContainSingle("other servers' rows are never touched by a write");

        // Clock moved back: a write older than the newest two is dropped in the same transaction; the two are unchanged.
        var beforeOld = Dump(path, "S");
        Row("S", 1500, "A", 99);
        Dump(path, "S").Should().Equal(beforeOld);
        Dump(path, "OTHER").Should().ContainSingle();
        svc.ComputeDeltaDatabases("S").Should().ContainSingle().Which.DeltaExecs.Should().Be(2);
    }

    [Fact]
    public void Deltas_after_ten_writes_equal_deltas_from_the_last_two_alone()
    {
        // F3: counters grow by k*k, so the step between writes k-1 and k is 2k-1: a different step for every pair, and
        // only the NEWEST pair (k = 8, 9: counter factor 64 -> 81, step 17) gives the expected delta. A bound that kept
        // any other pair (the two oldest, say) gives a different total.
        var path = NewPath("ten");
        var svc = Svc(path);
        for (int k = 0; k < 10; k++)
        {
            svc.InsertTestSnapshot("S", 1_000L * (k + 1), Rows(120, k * k));
            svc.InsertTestSnapshot("T", 1_000L * (k + 1), Rows(60, 2 * k * k, 3));
        }

        var freshPath = NewPath("ten-ref");
        var fresh = Svc(freshPath);
        fresh.InsertTestSnapshot("S", 9_000, Rows(120, 64));
        fresh.InsertTestSnapshot("S", 10_000, Rows(120, 81));

        var a = svc.ComputeDeltaDatabases("S");
        var b = fresh.ComputeDeltaDatabases("S");
        a.Should().NotBeEmpty();
        a.Should().Equal(b);
        // Independent of the reference file: execs grow by k*(i+1) per row i (Rows), so the newest pair moves 17*(i+1).
        a.Sum(r => r.DeltaExecs).Should().Be(17L * (120 * 121 / 2), "only the newest two snapshots (k = 8 and 9) give step 17");
        svc.ComputeDeltaObjects("S", 5).Should().Equal(fresh.ComputeDeltaObjects("S", 5));
        svc.ComputeDeltaStatements("S", 5, null).Should().Equal(fresh.ComputeDeltaStatements("S", 5, null));
    }

    // ── INV-B3 journal_size_limit (F2) ───────────────────────────────────

    /// <summary>F2: <c>PRAGMA journal_size_limit</c> (INV-B3) is what gives a grown <c>-wal</c> back. One write whose
    /// single transaction is bigger than the limit grows the WAL above it; after a checkpoint, the next write restarts the
    /// WAL and SQLite trims the file to the limit at that commit. Without the pragma the WAL keeps its peak size for as
    /// long as the pool holds the file open.</summary>
    [Fact]
    public void The_wal_is_trimmed_to_the_journal_size_limit_after_a_checkpoint()
    {
        var path = NewPath("wal");
        var svc = Svc(path);
        svc.InsertTestSnapshot("S", 1_000, Rows(30_000));
        var walPeak = new FileInfo(path + "-wal").Length;
        _out.WriteLine($"wal after the big write: {walPeak} bytes (limit {CodeHotspotsCacheService.JournalSizeLimitBytes})");
        walPeak.Should().BeGreaterThan(CodeHotspotsCacheService.JournalSizeLimitBytes,
            "precondition: one transaction bigger than the limit grows the WAL above it");

        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            using var r = cmd.ExecuteReader();
            r.Read().Should().BeTrue();
            var (busy, log, done) = (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
            _out.WriteLine($"checkpoint: busy={busy} log={log} checkpointed={done}");
            busy.Should().Be(0);
            done.Should().Be(log, "precondition: the checkpoint copied every frame, so the next write restarts the WAL");
        }

        svc.InsertTestSnapshot("S", 2_000, Rows(20, 1, 7));
        var walAfter = new FileInfo(path + "-wal").Length;
        _out.WriteLine($"wal after the next small write: {walAfter} bytes");
        walAfter.Should().BeLessThanOrEqualTo(CodeHotspotsCacheService.JournalSizeLimitBytes,
            "INV-B3: the writing connection's journal_size_limit trims the WAL at the first write after a checkpoint");
    }

    // ── INV-B6 one consistent read of the pair (F4) ──────────────────────

    /// <summary>F4 / INV-B6: a delta read racing captures never sees half a pair. Every row's counters grow on every
    /// write, so whenever two snapshots exist (always, after the first two writes: INV-B1 keeps two) the database-grain
    /// delta is NON-empty. Before INV-B6 the pair was chosen by one query and its rows loaded by later queries on other
    /// connections; a capture committing in between deleted the older snapshot (INV-B1) and the page got HasDelta=true and
    /// an empty delta. One writer and one reader (more readers block the writer more and race less), small snapshots so
    /// writes are frequent, stopped at the first half pair or after 5 seconds.</summary>
    [Fact]
    public void A_delta_read_racing_captures_never_sees_half_a_pair()
    {
        const int rows = 5;
        var path = NewPath("race");
        var log = new ListLogger();
        var svc = Svc(path, log);
        svc.InsertTestSnapshot("S", 1_000, Rows(rows, 0));
        svc.InsertTestSnapshot("S", 2_000, Rows(rows, 1));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(5);
        long writes = 0, reads = 0, halfPairs = 0, notDelta = 0;
        var stop = 0;
        var writer = System.Threading.Tasks.Task.Run(() =>
        {
            for (int k = 2; System.Threading.Volatile.Read(ref stop) == 0 && sw.Elapsed < limit; k++)
            {
                svc.InsertTestSnapshot("S", 1_000L * (k + 1), Rows(rows, k));
                System.Threading.Interlocked.Increment(ref writes);
            }
        });
        try
        {
            while (sw.Elapsed < limit)
            {
                if (!svc.HasDelta("S")) { notDelta++; continue; }
                reads++;
                if (svc.ComputeDeltaDatabases("S").Count == 0) { halfPairs++; break; }
            }
        }
        finally
        {
            System.Threading.Volatile.Write(ref stop, 1);
            writer.Wait();
        }
        _out.WriteLine($"race: {sw.ElapsedMilliseconds} ms, writes={writes} reads={reads} halfPairs={halfPairs} hasDeltaFalse={notDelta}");
        foreach (var e in log.Entries.Where(e => e.Level >= LogLevel.Warning)) _out.WriteLine($"{e.Level}: {e.Message}");

        halfPairs.Should().Be(0, "INV-B6: the pair a delta compares is read in ONE consistent read");
        notDelta.Should().Be(0, "two snapshots exist at every committed state after the first two writes");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
        writes.Should().BeGreaterThanOrEqualTo(5, "the reads raced real captures");
        reads.Should().BeGreaterThanOrEqualTo(5);
    }
}
