/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;
using Result = SQLTriage.Data.SqliteCipherHelper.StoreFormatResult;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane governance-history-repair-at-start, 2026-11-18): for every store the start step rules on
/// (<c>SqliteCipherHelper.RuledStoreNames</c>, minus the one that owns its format), "can this file give its free pages
/// back" is decided by a TEST of the file (<c>SqliteIncrementalVacuum</c> runs and leaves no free page), never by the
/// <c>auto_vacuum</c> value in its header. A file that fails the test with SQLite error 11, or keeps free pages, is
/// rewritten once at start through the same guarded rewrite as a file not yet at auto_vacuum 2.
///
/// <para>Rows of the brief's shape table: H1, H2, H3 (healthy files), S22, S23 (a guard of the batched page return
/// defers it on a sound file; lane wait-history-five-minute-sums), D1, D2, D3, D6 (a damaged free-list pointer map,
/// on a PLAIN file this class damages itself, ruling C12), D4 (held by another connection), D7 (read-only file), X1
/// (the census over the registry). Row D8 (the disk fills during the test) is not built: the start step has no seam
/// that makes SQLite return error 13 without a full disk; the branch it would take (any code but 5, 6 and 11) is the
/// one D7 runs. The box rows on a copy of a real damaged store are <c>StoreRepairAtStartLiveTests</c>.</para>
///
/// <para>These tests call the seams (<c>ConvertStores</c>, <c>EnsureIncrementalFormat</c>): the public
/// <c>ConvertStoresAtStart</c> runs once per data directory per process.</para>
/// </summary>
public sealed class StoreRepairAtStartTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root;
    private readonly List<string> _readOnly = new();

    public StoreRepairAtStartTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(Path.GetTempPath(), "sras-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in _readOnly)
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* test cleanup */ }
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────

    private string NewDir(string tag)
    {
        var d = Path.Combine(_root, tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Pooling=False";

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? -1 : Convert.ToInt64(v);
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        cmd.ExecuteNonQuery();
    }

    private static string At(string dir, string store) => SqliteCipherHelper.StorePathAtStart(dir, store);

    private static string InsertRows(string table, int rows) =>
        $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows}) "
        + $"INSERT INTO {table} (id, v) SELECT i, hex(randomblob(150)) FROM n;";

    /// <summary>Count and SHA-256 over every row of <paramref name="table"/>, in id order.</summary>
    private static (long Rows, string Sum) Checksum(SqliteConnection c, string table = "rows_t")
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT id, v FROM {table} ORDER BY id;";
        using var r = cmd.ExecuteReader();
        long n = 0;
        var sb = new System.Text.StringBuilder();
        while (r.Read()) { n++; sb.Append(r.GetInt64(0)).Append('|').Append(r.GetString(1)).Append('\n'); }
        return (n, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))));
    }

    private static string FileHash(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    /// <summary>The file's length and SHA-256 with the two header fields SQLite bumps on every commit zeroed: the file
    /// change counter (bytes 24-27) and the version-valid-for number (bytes 92-95). Row D6.</summary>
    private static string FileHashWithoutChangeCounter(string path)
    {
        byte[] bytes;
        using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[s.Length];
            s.ReadExactly(bytes);
        }
        Array.Clear(bytes, 24, 4);
        Array.Clear(bytes, 92, 4);
        return bytes.Length + ":" + Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>An encrypted store file made by this build's opener (so it is born auto_vacuum 2), with
    /// <paramref name="rows"/> rows, of which the first <paramref name="delete"/> are deleted again: the delete leaves
    /// free pages the file has not given back. Pools released. Returns its path.</summary>
    private static string MakeStore(string dir, string name, int rows, int delete)
    {
        var path = At(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            Exec(c, "CREATE TABLE IF NOT EXISTS rows_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); " + InsertRows("rows_t", rows));
            if (delete > 0) Exec(c, $"DELETE FROM rows_t WHERE id <= {delete};");
            Assert.Equal(2L, Scalar(c, "PRAGMA auto_vacuum;"));
        }
        SqliteConnection.ClearAllPools();
        return path;
    }

    private static (long Mode, long Free, (long Rows, string Sum) Sum) Read(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        return (Scalar(c, "PRAGMA auto_vacuum;"), Scalar(c, "PRAGMA freelist_count;"), Checksum(c));
    }

    private sealed class CapturingSink : Serilog.Core.ILogEventSink
    {
        private readonly List<(Serilog.Events.LogEventLevel Level, string Message)> _events = new();
        public void Emit(Serilog.Events.LogEvent e) { lock (_events) _events.Add((e.Level, e.RenderMessage())); }
        public List<(Serilog.Events.LogEventLevel Level, string Message)> All() { lock (_events) return _events.ToList(); }
        public List<string> At(Serilog.Events.LogEventLevel level) => All().Where(x => x.Level == level).Select(x => x.Message).ToList();
        public List<string> Above(Serilog.Events.LogEventLevel level) => All().Where(x => x.Level > level).Select(x => $"[{x.Level}] {x.Message}").ToList();
    }

    private static (Serilog.ILogger Log, CapturingSink Sink) NewLog()
    {
        var sink = new CapturingSink();
        return (new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger(), sink);
    }

    private IReadOnlyList<SqliteCipherHelper.StoreFormatOutcome> RunStart(string dir, Serilog.ILogger log, CapturingSink sink, int busySeconds = 30)
    {
        var outcomes = SqliteCipherHelper.ConvertStores(dir, log, _ => long.MaxValue, () => long.MaxValue, busySeconds);
        foreach (var o in outcomes.Where(o => o.Result != Result.Absent))
            _out.WriteLine($"{o.Store}: {o.Result} {o.BytesBefore}->{o.BytesAfter} bytes {o.Seconds:F2}s");
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");
        return outcomes;
    }

    private static readonly Serilog.Events.LogEventLevel Info = Serilog.Events.LogEventLevel.Information;
    private static readonly Serilog.Events.LogEventLevel Warn = Serilog.Events.LogEventLevel.Warning;
    private static readonly Serilog.Events.LogEventLevel Err = Serilog.Events.LogEventLevel.Error;

    // ── the damaged fixture (ruling C12) ─────────────────────────────────────────────────────────

    private const int PtrmapFreePage = 2;   // SQLite's PTRMAP_FREEPAGE
    private const int PtrmapRootPage = 1;   // SQLite's PTRMAP_ROOTPAGE: incremental vacuum stops with error 11 on it

    /// <summary>
    /// A PLAIN auto_vacuum 2 file in journal_mode DELETE whose LAST page is free, with that page's 5-byte pointer-map
    /// entry (on page 2, at file offset <c>pageSize + 5 * (P - 3)</c>) overwritten to say "root page". That is the shape
    /// of the damaged live store: the header reads 2, free pages exist, and incremental vacuum fails with error 11.
    /// With <paramref name="damageLeaf"/> a leaf page of <c>rows_t</c> also gets an invalid header byte, so a full
    /// VACUUM fails too (row D6). The fixture proves itself before it returns: integrity_check names a pointer-map
    /// entry, and the one helper throws SQLite error 11 on a copy.
    /// </summary>
    private string MakeDamaged(string dir, string name, bool damageLeaf = false)
    {
        var path = At(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long pageSize, pages, root;
        using (var c = new SqliteConnection(Cs(path)))
        {
            c.Open();
            Exec(c, "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = DELETE;");
            Exec(c, "CREATE TABLE rows_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); " + InsertRows("rows_t", 200));
            Exec(c, "CREATE TABLE gone_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); " + InsertRows("gone_t", 600));
            Exec(c, "DROP TABLE gone_t;");
            pageSize = Scalar(c, "PRAGMA page_size;");
            pages = Scalar(c, "PRAGMA page_count;");
            root = Scalar(c, "SELECT rootpage FROM sqlite_master WHERE name = 'rows_t';");
            Assert.Equal(2L, Scalar(c, "PRAGMA auto_vacuum;"));
            Assert.True(Scalar(c, "PRAGMA freelist_count;") > 0, "fixture: the dropped table left no free page");
        }
        SqliteConnection.ClearAllPools();
        Assert.True(pages <= 2 + pageSize / 5, $"fixture: {pages} pages do not fit the first pointer-map page");

        var bytes = File.ReadAllBytes(path);
        var entry = pageSize + 5 * (pages - 3);
        Assert.True(bytes[entry] == PtrmapFreePage, $"fixture: the last page ({pages}) is not a free page (pointer-map type {bytes[entry]})");
        bytes[entry] = PtrmapRootPage;
        if (damageLeaf)
        {
            var at = (root - 1) * pageSize;
            if (bytes[at] == 0x05)   // an interior table page: its right-most child is a leaf
            {
                var child = (bytes[at + 8] << 24) | (bytes[at + 9] << 16) | (bytes[at + 10] << 8) | bytes[at + 11];
                at = (child - 1) * pageSize;
            }
            Assert.True(bytes[at] == 0x0D, $"fixture: the page at offset {at} is not a table leaf (type {bytes[at]})");
            bytes[at] = 0xFF;
        }
        File.WriteAllBytes(path, bytes);

        // The fixture proves itself on a COPY, so the file handed to the test is untouched.
        var probe = path + ".probe";
        File.Copy(path, probe);
        using (var c = new SqliteConnection(Cs(probe)))
        {
            c.Open();
            var report = new List<string>();
            try
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) report.Add(r.GetString(0));
            }
            catch (SqliteException ex) when (damageLeaf) { report.Add($"integrity_check threw SQLite error {ex.SqliteErrorCode}"); }
            _out.WriteLine("fixture integrity_check: " + string.Join(" / ", report));
            if (!damageLeaf)
                Assert.Contains(report, l => l.Contains("ptr map", StringComparison.OrdinalIgnoreCase));
            var ex11 = Assert.Throws<SqliteException>(() => SqliteIncrementalVacuum.Run(c));
            _out.WriteLine($"fixture helper: SQLite error {ex11.SqliteErrorCode}");
            Assert.Equal(11, ex11.SqliteErrorCode);
        }
        SqliteConnection.ClearAllPools();
        File.Delete(probe);
        return path;
    }

    // ── H1: healthy, no free page ────────────────────────────────────────────────────────────────

    [Fact]
    public void H1_a_file_with_no_free_page_is_left_alone_and_logs_nothing_above_debug()
    {
        var dir = NewDir("h1");
        var path = MakeStore(dir, "governance-history.db", rows: 400, delete: 0);
        var before = Read(path);
        Assert.Equal(0L, before.Free);
        SqliteConnection.ClearAllPools();
        var hash = FileHash(path);
        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log, sink);
        SqliteConnection.ClearAllPools();
        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == Result.AlreadyIncremental);
        Assert.Empty(sink.Above(Serilog.Events.LogEventLevel.Debug));
        Assert.Equal(hash, FileHash(path));                              // byte-identical
        Assert.Equal(before, Read(path));
    }

    // ── H2 / H3: free pages and a sound map: the test returns them, no rewrite ───────────────────

    private void SoundFreeListCase(string tag, string store, int rows, int delete)
    {
        var dir = NewDir(tag);
        var path = MakeStore(dir, store, rows, delete);
        var before = Read(path);
        SqliteConnection.ClearAllPools();
        var bytesBefore = new FileInfo(path).Length;
        Assert.True(before.Free > 0, "fixture: the delete left no free page");
        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log, sink);
        var after = Read(path);
        SqliteConnection.ClearAllPools();
        var bytesAfter = new FileInfo(path).Length;
        _out.WriteLine($"{tag}: freelist_count {before.Free} -> {after.Free}; file {bytesBefore} -> {bytesAfter} bytes");

        Assert.Contains(outcomes, o => o.Store == store && o.Result == Result.AlreadyIncremental);
        Assert.Equal(0L, after.Free);
        Assert.Equal(2L, after.Mode);
        Assert.Equal(before.Sum, after.Sum);
        Assert.True(bytesAfter < bytesBefore, $"the file did not shrink: {bytesBefore} -> {bytesAfter} bytes");
        var info = sink.At(Info);
        Assert.Single(info);
        Assert.Contains(store, info[0], StringComparison.Ordinal);
        Assert.Contains($"returned {before.Free} free pages", info[0], StringComparison.Ordinal);
        Assert.Empty(sink.Above(Info));
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Rewrit", StringComparison.Ordinal) || m.Message.Contains("Repair", StringComparison.Ordinal));
    }

    [Fact]
    public void H2_free_pages_with_a_sound_map_are_returned_by_the_test_with_no_rewrite() =>
        SoundFreeListCase("h2", "alert-history.db", rows: 400, delete: 300);

    [Fact]
    public void H3_a_large_sound_free_list_is_returned_by_the_test_with_no_rewrite() =>
        SoundFreeListCase("h3", "governance-history.db", rows: 20000, delete: 20000);

    // ── D1: the damaged file is repaired, rows kept, and a purge then returns its pages ──────────

    [Fact]
    public void D1_a_file_that_cannot_return_its_free_pages_is_repaired_and_keeps_every_row()
    {
        var dir = NewDir("d1");
        var path = MakeDamaged(dir, "governance-history.db");
        (long Rows, string Sum) before;
        using (var c = new SqliteConnection(Cs(path))) { c.Open(); before = Checksum(c); }
        SqliteConnection.ClearAllPools();

        var (log, sink) = NewLog();
        using var conn = new SqliteConnection(Cs(path));
        conn.Open();
        Assert.Equal(2L, Scalar(conn, "PRAGMA auto_vacuum;"));          // the header says "fine"
        var freeBefore = Scalar(conn, "PRAGMA freelist_count;");
        var outcome = SqliteCipherHelper.EnsureIncrementalFormat(conn, path, log, _ => long.MaxValue, () => long.MaxValue);
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");
        _out.WriteLine($"D1: {outcome.Result}; freelist_count {freeBefore} -> {Scalar(conn, "PRAGMA freelist_count;")}; {outcome.BytesBefore} -> {outcome.BytesAfter} bytes");

        Assert.Equal(Result.Repaired, outcome.Result);
        Assert.True(freeBefore > 0);
        Assert.Equal(0L, Scalar(conn, "PRAGMA freelist_count;"));
        Assert.Equal(2L, Scalar(conn, "PRAGMA auto_vacuum;"));
        Assert.True(outcome.BytesAfter < outcome.BytesBefore, $"the file did not shrink: {outcome.BytesBefore} -> {outcome.BytesAfter}");
        Assert.Equal(before, Checksum(conn));
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", Convert.ToString(check.ExecuteScalar()));
        }

        var info = sink.At(Info);
        Assert.Equal(2, info.Count);
        // The size sits beside the store name, not after "free pages" (it is the file's size).
        Assert.Contains($"Repairing \"governance-history.db\" ({outcome.BytesBefore} bytes): it cannot return its free pages; this start takes longer",
            info[0], StringComparison.Ordinal);
        Assert.Contains("Repaired \"governance-history.db\"", info[1], StringComparison.Ordinal);
        Assert.Contains("bytes before", info[1], StringComparison.Ordinal);
        Assert.Contains("bytes after", info[1], StringComparison.Ordinal);
        Assert.Empty(sink.Above(Info));

        // The purge that failed before now gives its pages back.
        Exec(conn, "DELETE FROM rows_t WHERE id <= 150;");
        var freed = Scalar(conn, "PRAGMA freelist_count;");
        Assert.True(freed > 0, "fixture: the delete left no free page");
        Assert.Equal(freed, SqliteIncrementalVacuum.Run(conn));
        Assert.Equal(0L, Scalar(conn, "PRAGMA freelist_count;"));
    }

    // ── D2 / D3: a short guard stops the repair, says purges are failing, and leaves the file ────

    private void ShortGuardCase(string tag, bool disk)
    {
        var dir = NewDir(tag);
        var path = MakeDamaged(dir, "governance-history.db");
        var size = new FileInfo(path).Length;
        var hash = FileHash(path);
        var (log, sink) = NewLog();
        SqliteCipherHelper.StoreFormatOutcome outcome;
        using (var conn = new SqliteConnection(Cs(path)))
        {
            conn.Open();
            outcome = SqliteCipherHelper.EnsureIncrementalFormat(conn, path, log,
                _ => disk ? size + SqliteCipherHelper.ConvertDiskMarginBytes - 1 : long.MaxValue,
                () => disk ? long.MaxValue : size + SqliteCipherHelper.ConvertMemoryMarginBytes - 1);
        }
        SqliteConnection.ClearAllPools();
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        Assert.Equal(disk ? Result.DiskShort : Result.MemoryShort, outcome.Result);
        var warnings = sink.At(Warn);
        Assert.Single(warnings);
        Assert.Contains("governance-history.db", warnings[0], StringComparison.Ordinal);
        Assert.Contains(disk ? "free on its disk" : "available memory", warnings[0], StringComparison.Ordinal);
        Assert.Contains("purges on this file are failing", warnings[0], StringComparison.Ordinal);
        Assert.Empty(sink.At(Err));
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Repairing", StringComparison.Ordinal));
        Assert.Equal(hash, FileHash(path));                              // byte-identical
    }

    [Fact]
    public void D2_too_little_free_disk_stops_the_repair_with_one_warning_and_leaves_the_file() => ShortGuardCase("d2", disk: true);

    [Fact]
    public void D3_too_little_memory_stops_the_repair_with_one_warning_and_leaves_the_file() => ShortGuardCase("d3", disk: false);

    // ── D4: held by another connection: Failed, one Warning, no repair, the start goes on ────────

    [Fact]
    public void D4_a_file_another_connection_holds_for_writing_is_not_repaired_and_the_start_goes_on()
    {
        var dir = NewDir("d4");
        var held = MakeStore(dir, "governance-history.db", rows: 400, delete: 300);
        var other = MakeStore(dir, "uptime.db", rows: 400, delete: 300);
        using var holder = SqliteCipherHelper.OpenEncrypted(Cs(held));   // another process's connection
        var freeBefore = Scalar(holder, "PRAGMA freelist_count;");
        Assert.True(freeBefore > 0);
        Exec(holder, "BEGIN IMMEDIATE;");
        try
        {
            var (log, sink) = NewLog();
            var outcomes = RunStart(dir, log, sink, busySeconds: 1);
            Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == Result.Failed);
            var warnings = sink.At(Warn);
            Assert.Single(warnings);
            Assert.Contains("governance-history.db", warnings[0], StringComparison.Ordinal);
            Assert.Contains("held by another process", warnings[0], StringComparison.Ordinal);
            Assert.Empty(sink.At(Err));
            Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Repair", StringComparison.Ordinal) || m.Message.Contains("Rewrit", StringComparison.Ordinal));
            Assert.Equal(freeBefore, Scalar(holder, "PRAGMA freelist_count;"));                     // untouched
            Assert.Contains(outcomes, o => o.Store == "uptime.db" && o.Result == Result.AlreadyIncremental);   // the start went on
        }
        finally
        {
            Exec(holder, "ROLLBACK;");
        }
        holder.Close();
        Assert.Equal(0L, Read(other).Free);
    }

    // ── D6: the rewrite itself fails: RepairFailed, one Error, nothing thrown ─────────────────────

    [Fact]
    public void D6_a_repair_whose_rewrite_fails_reports_RepairFailed_with_one_error()
    {
        var dir = NewDir("d6");
        var path = MakeDamaged(dir, "governance-history.db", damageLeaf: true);
        var hash = FileHashWithoutChangeCounter(path);
        var (log, sink) = NewLog();
        SqliteCipherHelper.StoreFormatOutcome outcome;
        using (var conn = new SqliteConnection(Cs(path)))
        {
            conn.Open();
            outcome = SqliteCipherHelper.EnsureIncrementalFormat(conn, path, log, _ => long.MaxValue, () => long.MaxValue);
        }
        SqliteConnection.ClearAllPools();
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        Assert.Equal(Result.RepairFailed, outcome.Result);
        var errors = sink.At(Err);
        Assert.Single(errors);
        Assert.Contains("governance-history.db", errors[0], StringComparison.Ordinal);
        Assert.Contains("purges on this file are failing", errors[0], StringComparison.Ordinal);
        Assert.Empty(sink.At(Warn));
        // Left as it was: the same size and the same bytes, except the header's change counter, which the rewrite's
        // own "PRAGMA auto_vacuum = INCREMENTAL" commits before VACUUM fails (the cause was measured on a plain
        // SQLite 3.50.4 with the same fixture: only bytes 27 and 95 differ; this build's full-file hash differs too).
        Assert.Equal(hash, FileHashWithoutChangeCounter(path));
    }

    // ── D7: a read-only file: Failed, one Warning, no rewrite ────────────────────────────────────

    [Fact]
    public void D7_a_read_only_file_is_left_with_one_warning_and_no_rewrite()
    {
        var dir = NewDir("d7");
        var path = MakeStore(dir, "governance-history.db", rows: 400, delete: 300);
        var other = MakeStore(dir, "uptime.db", rows: 400, delete: 300);
        var hash = FileHash(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        _readOnly.Add(path);

        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log, sink, busySeconds: 1);
        SqliteConnection.ClearAllPools();

        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == Result.Failed);
        var warnings = sink.At(Warn);
        Assert.Single(warnings);
        Assert.Contains("governance-history.db", warnings[0], StringComparison.Ordinal);
        Assert.Contains("SQLite error 8", warnings[0], StringComparison.Ordinal);       // ruling C6: the Warning names the code
        Assert.Empty(sink.At(Err));
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Repair", StringComparison.Ordinal) || m.Message.Contains("Rewrit", StringComparison.Ordinal));
        Assert.Equal(hash, FileHash(path));
        Assert.Contains(outcomes, o => o.Store == "uptime.db" && o.Result == Result.AlreadyIncremental);       // the start went on
        Assert.Equal(0L, Read(other).Free);
    }

    // ── S22 / S23 (lane wait-history-five-minute-sums, F8): a guard of the batched page return defers it ──────
    // A SOUND file whose page return a guard stops is not a failed test: PageReturnDeferred, ONE Information line, no
    // rewrite, no "purges are failing" warning, the file intact.

    private static void AssertDeferredQuietly(CapturingSink sink, string store, string because)
    {
        var info = sink.At(Info);
        Assert.Single(info);
        Assert.Contains("\"" + store + "\"", info[0], StringComparison.Ordinal);
        Assert.Contains(because, info[0], StringComparison.Ordinal);
        Assert.Empty(sink.Above(Info));
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Repair", StringComparison.Ordinal)
            || m.Message.Contains("Rewrit", StringComparison.Ordinal)
            || m.Message.Contains("purges on this file are failing", StringComparison.Ordinal));
    }

    [Fact]
    public void S23_a_guard_short_of_disk_defers_the_page_return_on_a_sound_file_with_no_rewrite()
    {
        var dir = NewDir("s23");
        var path = MakeStore(dir, "governance-history.db", rows: 2000, delete: 1500);
        var before = Read(path);
        SqliteConnection.ClearAllPools();
        Assert.True(before.Free > 0, "fixture: the delete left no free page");
        var hash = FileHash(path);
        var (log, sink) = NewLog();
        SqliteCipherHelper.StoreFormatOutcome outcome;
        using (var conn = SqliteCipherHelper.OpenEncrypted(Cs(path)))
            // Free disk = the margin alone: the first batch needs its pages on top of it.
            outcome = SqliteCipherHelper.EnsureIncrementalFormat(conn, path, log,
                _ => SqliteCipherHelper.ConvertDiskMarginBytes, () => long.MaxValue);
        SqliteConnection.ClearAllPools();
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        Assert.Equal(Result.PageReturnDeferred, outcome.Result);
        AssertDeferredQuietly(sink, "governance-history.db", "free on its disk");
        Assert.Equal(hash, FileHash(path));                              // byte-identical: no batch ran
        Assert.Equal(before, Read(path));
    }

    [Fact]
    public void S22_a_reader_holding_the_wal_stops_the_batches_and_defers_with_the_file_intact()
    {
        var dir = NewDir("s22");
        var path = MakeStore(dir, "governance-history.db", rows: 2000, delete: 1500);
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path))) Exec(c, "PRAGMA journal_mode=WAL;");
        SqliteConnection.ClearAllPools();
        var before = Read(path);
        SqliteConnection.ClearAllPools();
        Assert.True(before.Free > 0, "fixture: the delete left no free page");

        var (log, sink) = NewLog();
        SqliteCipherHelper.StoreFormatOutcome outcome;
        using (var reader = SqliteCipherHelper.OpenEncrypted(Cs(path)))   // another process reading an older snapshot
        {
            Exec(reader, "BEGIN;");
            Assert.Equal(500L, Scalar(reader, "SELECT count(*) FROM rows_t;"));
            using (var conn = SqliteCipherHelper.OpenEncrypted(Cs(path)))
                outcome = SqliteCipherHelper.EnsureIncrementalFormat(conn, path, log, _ => long.MaxValue, () => long.MaxValue, busySeconds: 1);
            Exec(reader, "ROLLBACK;");
        }
        SqliteConnection.ClearAllPools();
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        Assert.Equal(Result.PageReturnDeferred, outcome.Result);
        AssertDeferredQuietly(sink, "governance-history.db", "another connection is reading it");
        var after = Read(path);
        Assert.Equal(before.Sum, after.Sum);                             // every row kept
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            using var check = c.CreateCommand();
            check.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", Convert.ToString(check.ExecuteScalar()));
        }
    }

    // ── X1: the census: every store the start step rules on takes the test ───────────────────────

    /// <summary>
    /// CENSUS over <c>SqliteCipherHelper.RuledStoreNames</c> (read from the loaded product assembly; no list of its own):
    /// every store that does not own its format is laid down at the path its opener builds
    /// (<c>StorePathAtStart</c>, pinned by StoreIncrementalFormatTests.PM1), at auto_vacuum 2 WITH free pages, and one
    /// start must leave it with none. A store the start step skips on its header value keeps its free pages and turns
    /// this red (mutation: restore the early return at auto_vacuum 2).
    /// </summary>
    [Fact]
    public void X1_every_registry_store_is_tested_for_page_return()
    {
        var dir = NewDir("x1");
        var stores = SqliteCipherHelper.RuledStoreNames
            .Where(n => !SqliteCipherHelper.OwnsFormat(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(stores.Length >= 13, $"the registry lists {stores.Length} stores that take the test");   // liveness, not a pin
        var freeBefore = new Dictionary<string, long>();
        foreach (var s in stores)
        {
            var before = Read(MakeStore(dir, s, rows: 400, delete: 300));
            Assert.True(before.Mode == 2 && before.Free > 0, $"fixture: {s} is at auto_vacuum {before.Mode} with {before.Free} free pages");
            freeBefore[s] = before.Free;
        }
        SqliteConnection.ClearAllPools();

        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log, sink);

        var problems = new List<string>();
        var info = sink.At(Info);
        foreach (var s in stores)
        {
            var after = Read(At(dir, s));
            if (after.Free != 0) problems.Add($"{s}: {after.Free} of {freeBefore[s]} free pages left after one start: it was not tested");
            if (!outcomes.Any(o => o.Store == s && o.Result == Result.AlreadyIncremental)) problems.Add($"{s}: no AlreadyIncremental outcome");
            if (!info.Any(m => m.Contains("\"" + s + "\"", StringComparison.Ordinal) && m.Contains("returned", StringComparison.Ordinal)))
                problems.Add($"{s}: no Information line with the pages it returned");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Empty(sink.Above(Info));
    }
}
