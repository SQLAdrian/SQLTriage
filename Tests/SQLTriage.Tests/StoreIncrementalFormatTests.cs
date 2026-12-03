/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-H1 (lane bundle-history-stores-honest, member sqlcipher-stores-auto-vacuum-never-takes-effect): every encrypted
/// store reads back <c>PRAGMA auto_vacuum = 2</c> (INCREMENTAL) once this build has opened it (a fresh file, D1) or
/// started over it (an existing file, D2' <c>SqliteCipherHelper.ConvertStoresAtStart</c>), and every prune gives its
/// pages back through <see cref="SqliteIncrementalVacuum"/> (row P1; the site census is
/// <c>GovernanceHistoryPurgeVacuumCensusTests</c>). Rows F1-F14, S2-S9, P1, PM1 and PM2 are the brief's shape table; row S1
/// (the start order) is <c>StoreFormatStartOrderCensusTests</c>.
///
/// <para>PM2: every start-step row lays its data directory out like a real install. Each store file is placed at
/// <c>SqliteCipherHelper.StorePathAtStart</c> (its folder: the root, <c>Data</c> or <c>Data/Caching</c>), and PM1 proves that
/// path is the one each store's own opener builds.</para>
///
/// <para>Every file here is built by this build's own code on a scratch folder (ruling R2): never a live store or key.
/// A non-incremental file is made the way the critic ruled (C16): create it through the opener, run
/// <c>PRAGMA auto_vacuum=NONE; VACUUM;</c> (or FULL), release the pools, COPY it to a fresh folder, then start over the
/// copy.</para>
///
/// <para>The new API (<c>ConvertStores</c>, <c>ConvertStoresAtStart</c>) is reached BY NAME, so this class compiles
/// against the base build (dev 12a23d24) and its rows run there RED on behaviour: on the base a start does nothing to a
/// store file but open it, which is what <see cref="RunStart"/> falls back to when the method is absent.</para>
/// </summary>
public sealed class StoreIncrementalFormatTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root;

    public StoreIncrementalFormatTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(Path.GetTempPath(), "sif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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

    private static long Mode(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        return Scalar(c, "PRAGMA auto_vacuum;");
    }

    /// <summary>Count and SHA-256 over every row of the fixture table, in id order.</summary>
    private static (long Rows, string Sum) Checksum(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, v FROM rows_t ORDER BY id;";
        using var r = cmd.ExecuteReader();
        using var sha = SHA256.Create();
        long n = 0;
        var sb = new System.Text.StringBuilder();
        while (r.Read()) { n++; sb.Append(r.GetInt64(0)).Append('|').Append(r.GetString(1)).Append('\n'); }
        return (n, Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))));
    }

    /// <summary>A store-named file with real rows, made by this build's opener, then set to <paramref name="mode"/>
    /// (NONE or FULL) by VACUUM; pools released. Returns its path.</summary>
    private static string MakeFile(string dir, string name, string mode, int rows = 400)
    {
        var path = At(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            Exec(c, "CREATE TABLE IF NOT EXISTS rows_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); "
                    + $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows}) "
                    + "INSERT INTO rows_t (id, v) SELECT i, hex(randomblob(150)) FROM n;");
            Exec(c, $"PRAGMA auto_vacuum={mode}; VACUUM;");
        }
        SqliteConnection.ClearAllPools();
        return path;
    }

    /// <summary>Copies every file of <paramref name="from"/>, subfolders included, into a fresh folder (critic C16: start
    /// over a COPY).</summary>
    private string CopyDir(string from, string tag)
    {
        SqliteConnection.ClearAllPools();
        var to = NewDir(tag);
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target);
        }
        return to;
    }

    private sealed class CapturingSink : Serilog.Core.ILogEventSink
    {
        private readonly List<(Serilog.Events.LogEventLevel Level, string Message)> _events = new();
        public void Emit(Serilog.Events.LogEvent e) { lock (_events) _events.Add((e.Level, e.RenderMessage())); }
        public List<(Serilog.Events.LogEventLevel Level, string Message)> All() { lock (_events) return _events.ToList(); }
        public List<string> At(Serilog.Events.LogEventLevel level) => All().Where(x => x.Level == level).Select(x => x.Message).ToList();
    }

    private static (Serilog.ILogger Log, CapturingSink Sink) NewLog()
    {
        var sink = new CapturingSink();
        var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        return (log, sink);
    }

    private sealed record Outcome(string Store, string Result, long BytesBefore, long BytesAfter, double Seconds);

    private static List<Outcome> Outcomes(object? list)
    {
        var r = new List<Outcome>();
        if (list is not System.Collections.IEnumerable e) return r;
        foreach (var o in e)
        {
            var t = o!.GetType();
            object? P(string n) => t.GetProperty(n)!.GetValue(o);
            r.Add(new Outcome((string)P("Store")!, P("Result")!.ToString()!, (long)P("BytesBefore")!, (long)P("BytesAfter")!, (double)P("Seconds")!));
        }
        return r;
    }

    private static readonly MethodInfo? ConvertStoresMethod =
        typeof(SqliteCipherHelper).GetMethod("ConvertStores", BindingFlags.NonPublic | BindingFlags.Static);

    private static readonly MethodInfo? StorePathAtStartMethod =
        typeof(SqliteCipherHelper).GetMethod("StorePathAtStart", BindingFlags.NonPublic | BindingFlags.Static);

    /// <summary>Where a store's file goes in a scratch install (PM2): the start step's own path for it. On the base build
    /// (no start step) the flat folder.</summary>
    private static string At(string dir, string store) =>
        StorePathAtStartMethod == null ? Path.Combine(dir, store) : (string)StorePathAtStartMethod.Invoke(null, new object[] { dir, store })!;

    private static readonly MethodInfo? ConvertStoresAtStartMethod =
        typeof(SqliteCipherHelper).GetMethod("ConvertStoresAtStart", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

    /// <summary>One start over <paramref name="dir"/>. On the base (no start step) a start does nothing to a store file
    /// but open it, through the same opener every store uses: that is the fallback.</summary>
    private static List<Outcome> RunStart(string dir, Serilog.ILogger log,
        Func<string, long>? freeBytes = null, Func<long>? freeMemory = null, int busySeconds = 30)
    {
        if (ConvertStoresMethod == null)
        {
            foreach (var f in Directory.GetFiles(dir, "*.db", SearchOption.AllDirectories))
                try { using var c = SqliteCipherHelper.OpenEncrypted(Cs(f)); } catch { /* base: a refusal is the store's own path */ }
            return new List<Outcome>();
        }
        return Outcomes(ConvertStoresMethod.Invoke(null, new object[]
        {
            dir, log, freeBytes ?? (_ => long.MaxValue), freeMemory ?? (() => long.MaxValue), busySeconds,
        }));
    }

    private static List<Outcome> RunStartPublic(string dir, Serilog.ILogger log)
    {
        if (ConvertStoresAtStartMethod == null) return RunStart(dir, log);
        return Outcomes(ConvertStoresAtStartMethod.Invoke(null, ConvertStoresAtStartMethod.GetParameters().Length == 3
            ? new object[] { dir, log, false } : new object[] { dir, log }));
    }

    private static string[] NonOwningRegistryStores() =>
        SqliteCipherHelper.RuledStoreNames
            .Where(n => !string.Equals(n, "code-hotspots-cache.db", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();

    // ── F1, F1-async, F1b: fresh and re-initialised files are born INCREMENTAL (D1) ───────────────

    [Fact]
    public void F1_a_fresh_file_through_OpenEncrypted_is_born_incremental()
    {
        var path = Path.Combine(NewDir("f1"), "governance-history.db");
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        var mode = Scalar(c, "PRAGMA auto_vacuum;");
        _out.WriteLine($"F1 fresh file (sync opener): auto_vacuum={mode}");
        Assert.Equal(2L, mode);
    }

    [Fact]
    public async Task F1_a_fresh_file_through_OpenEncryptedAsync_is_born_incremental()
    {
        var path = Path.Combine(NewDir("f1a"), "alert-history.db");
        using var c = await SqliteCipherHelper.OpenEncryptedAsync(Cs(path));
        var mode = Scalar(c, "PRAGMA auto_vacuum;");
        _out.WriteLine($"F1 fresh file (async opener): auto_vacuum={mode}");
        Assert.Equal(2L, mode);
    }

    [Fact]
    public void F1b_a_re_initialised_EmptyOk_store_is_born_incremental()
    {
        // A file encrypted under a key nobody here has: the EmptyOk policy re-initialises it empty (CommitEncryption).
        var dir = NewDir("f1b");
        var path = Path.Combine(dir, "blocking-history.db");
        using (var foreign = new SqliteConnection(Cs(path)))
        {
            foreign.Open();
            Exec(foreign, "PRAGMA key = 'not-the-product-key'; CREATE TABLE x (a INTEGER); INSERT INTO x VALUES (1);");
        }
        SqliteConnection.ClearAllPools();
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        var mode = Scalar(c, "PRAGMA auto_vacuum;");
        _out.WriteLine($"F1b re-initialised blocking-history.db: auto_vacuum={mode}");
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = '_sqlcipher_init';"));
        Assert.Equal(2L, mode);
    }

    // ── S2 / F2 / F3: one start makes every non-owning registry store INCREMENTAL, rows kept ──────

    [Fact]
    public void S2_one_start_rewrites_every_registry_store_to_incremental_and_keeps_every_row()
    {
        var src = NewDir("s2src");
        var stores = NonOwningRegistryStores();
        Assert.True(stores.Length >= 13, $"the registry lists {stores.Length} non-owning stores");   // liveness, not a pin
        foreach (var s in stores) MakeFile(src, s, "NONE");
        var dir = CopyDir(src, "s2");
        // PM2: the scratch install has the real subfolders (root, Data, Data/Caching), not one flat folder.
        var folders = stores.Select(s => Path.GetDirectoryName(At(dir, s))!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _out.WriteLine("S2/PM2 folders: " + string.Join(", ", folders.Select(f => Path.GetRelativePath(dir, f))));
        Assert.True(folders.Count >= 3, $"PM2: the stores sit in {folders.Count} folder(s); a real install uses the root, Data and Data/Caching");
        var before = stores.ToDictionary(s => s, s => Checksum(At(dir, s)));
        foreach (var s in stores) Assert.Equal(0L, Mode(At(dir, s)));
        SqliteConnection.ClearAllPools();

        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log);
        foreach (var o in outcomes) _out.WriteLine($"S2 {o.Store}: {o.Result} {o.BytesBefore}->{o.BytesAfter} bytes {o.Seconds:F2}s");
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        var problems = new List<string>();
        foreach (var s in stores)
        {
            var p = At(dir, s);
            var mode = Mode(p);
            var after = Checksum(p);
            if (mode != 2) problems.Add($"{s}: auto_vacuum {mode} after one start, expected 2");
            if (after != before[s]) problems.Add($"{s}: rows {before[s].Rows}/{before[s].Sum[..8]} became {after.Rows}/{after.Sum[..8]}");
            if (!outcomes.Any(o => o.Store == s && o.Result == "Converted")) problems.Add($"{s}: no Converted outcome");
            var info = sink.At(Serilog.Events.LogEventLevel.Information);
            if (!info.Any(m => m.Contains("Rewriting \"" + s + "\" once to return disk space; this start takes longer", StringComparison.Ordinal)))
                problems.Add($"{s}: no 'Rewriting ... once' line before the rewrite");
            if (!info.Any(m => m.Contains("Rewrote \"" + s + "\"", StringComparison.Ordinal) && m.Contains("bytes before") && m.Contains("bytes after")))
                problems.Add($"{s}: no Information line with its sizes and seconds");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Empty(sink.At(Serilog.Events.LogEventLevel.Warning));
        Assert.Empty(sink.At(Serilog.Events.LogEventLevel.Error));
    }

    // ── S3: a second start reads the pragma and runs nothing ─────────────────────────────────────

    [Fact]
    public void S3_a_second_start_runs_no_rewrite()
    {
        var src = NewDir("s3src");
        MakeFile(src, "governance-history.db", "NONE");
        MakeFile(src, "alert-history.db", "NONE");
        var dir = CopyDir(src, "s3");
        var (log1, _) = NewLog();
        RunStart(dir, log1);
        var (log2, sink2) = NewLog();
        var second = RunStart(dir, log2);
        foreach (var o in second) _out.WriteLine($"S3 second start {o.Store}: {o.Result}");
        Assert.Equal(2L, Mode(At(dir, "governance-history.db")));
        Assert.Contains(second, o => o.Store == "governance-history.db" && o.Result == "AlreadyIncremental");
        Assert.Contains(second, o => o.Store == "alert-history.db" && o.Result == "AlreadyIncremental");
        Assert.DoesNotContain(second, o => o.Result == "Converted");
        Assert.DoesNotContain(sink2.All(), m => m.Message.Contains("Rewrit", StringComparison.Ordinal));
    }

    // ── F4: FULL is converted too ────────────────────────────────────────────────────────────────

    [Fact]
    public void F4_an_auto_vacuum_full_file_is_converted_to_incremental()
    {
        var src = NewDir("f4src");
        MakeFile(src, "scheduled-task-history.db", "FULL");
        var dir = CopyDir(src, "f4");
        var path = At(dir, "scheduled-task-history.db");
        Assert.Equal(1L, Mode(path));
        var before = Checksum(path);
        var (log, _) = NewLog();
        RunStart(dir, log);
        Assert.Equal(2L, Mode(path));
        Assert.Equal(before, Checksum(path));
    }

    // ── F6: the store that owns its format is left to its own pattern ────────────────────────────

    [Fact]
    public void F6_the_hotspots_cache_is_skipped_by_the_start_step()
    {
        var src = NewDir("f6src");
        MakeFile(src, "code-hotspots-cache.db", "NONE");
        var dir = CopyDir(src, "f6");
        var (log, _) = NewLog();
        var outcomes = RunStart(dir, log);
        Assert.Contains(outcomes, o => o.Store == "code-hotspots-cache.db" && o.Result == "OwnsFormat");
        Assert.Equal(0L, Mode(At(dir, "code-hotspots-cache.db")));
    }

    // ── F7 / F7b / S4: a short guard leaves the file and the start goes on ───────────────────────

    [Fact]
    public void F7_S4_too_little_free_disk_leaves_the_file_with_one_warning_and_the_start_goes_on()
    {
        var src = NewDir("f7src");
        MakeFile(src, "governance-history.db", "NONE");
        MakeFile(src, "alert-history.db", "NONE");
        var dir = CopyDir(src, "f7");
        var gov = At(dir, "governance-history.db");
        var size = new FileInfo(gov).Length;
        var (log, sink) = NewLog();
        // Disk short for governance only (exactly one byte under file + 64 MB); everything else has room.
        var outcomes = RunStart(dir, log, freeBytes: p => p.EndsWith("governance-history.db", StringComparison.OrdinalIgnoreCase)
            ? size + 64L * 1024 * 1024 - 1 : long.MaxValue);
        var warnings = sink.At(Serilog.Events.LogEventLevel.Warning);
        foreach (var w in warnings) _out.WriteLine("F7 warning: " + w);
        Assert.Single(warnings, w => w.Contains("governance-history.db", StringComparison.Ordinal) && w.Contains("free on its disk", StringComparison.Ordinal));
        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == "DiskShort");
        Assert.Equal(0L, Mode(gov));                                                  // unchanged
        Assert.Equal(2L, Mode(At(dir, "alert-history.db")));                // the start went on
    }

    [Fact]
    public void F7b_S4_too_little_memory_leaves_the_file_with_one_warning()
    {
        var src = NewDir("f7bsrc");
        MakeFile(src, "server-config-baselines.db", "NONE");
        var dir = CopyDir(src, "f7b");
        var path = At(dir, "server-config-baselines.db");
        var size = new FileInfo(path).Length;
        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log, freeMemory: () => size + 256L * 1024 * 1024 - 1);
        var warnings = sink.At(Serilog.Events.LogEventLevel.Warning);
        foreach (var w in warnings) _out.WriteLine("F7b warning: " + w);
        Assert.Single(warnings, w => w.Contains("server-config-baselines.db", StringComparison.Ordinal) && w.Contains("available memory", StringComparison.Ordinal));
        Assert.Contains(outcomes, o => o.Store == "server-config-baselines.db" && o.Result == "MemoryShort");
        Assert.Equal(0L, Mode(path));
    }

    [Fact]
    public void S4_guards_exactly_at_the_margin_let_the_rewrite_run()
    {
        // The other side of F7/F7b: free = file + 64 MB and memory = file + 256 MB are enough (>=, not >).
        var src = NewDir("s4src");
        MakeFile(src, "change-items.db", "NONE");
        var dir = CopyDir(src, "s4");
        var path = At(dir, "change-items.db");
        var size = new FileInfo(path).Length;
        var (log, sink) = NewLog();
        RunStart(dir, log, freeBytes: _ => size + 64L * 1024 * 1024, freeMemory: () => size + 256L * 1024 * 1024);
        Assert.Empty(sink.At(Serilog.Events.LogEventLevel.Warning));
        Assert.Equal(2L, Mode(path));
    }

    // ── F8 / F14 / S6: a held file is left, with one warning, and the start goes on ──────────────

    private void HeldFileCase(string store)
    {
        var src = NewDir("heldsrc");
        MakeFile(src, store, "NONE");
        MakeFile(src, "uptime.db", "NONE");
        var dir = CopyDir(src, "held");
        var path = At(dir, store);
        var before = Checksum(path);
        using var holder = SqliteCipherHelper.OpenEncrypted(Cs(path));   // another process's connection
        Exec(holder, "BEGIN IMMEDIATE;");
        try
        {
            var (log, sink) = NewLog();
            var outcomes = RunStart(dir, log, busySeconds: 1);
            var warnings = sink.At(Serilog.Events.LogEventLevel.Warning);
            foreach (var w in warnings) _out.WriteLine($"{store} held: warning: {w}");
            Assert.Single(warnings, w => w.Contains(store, StringComparison.Ordinal));
            Assert.Contains(outcomes, o => o.Store == store && o.Result == "Failed");
            Assert.Equal(0L, Scalar(holder, "PRAGMA auto_vacuum;"));                     // unchanged
            Assert.Equal(2L, Mode(At(dir, "uptime.db")));                       // the start went on
        }
        finally
        {
            Exec(holder, "ROLLBACK;");
        }
        Assert.Equal(before, Checksum(path));
    }

    [Fact]
    public void F8_a_file_another_connection_holds_for_writing_is_left_with_one_warning() => HeldFileCase("governance-history.db");

    [Fact]
    public void F14_S6_seat_register_held_by_another_process_is_left_with_one_warning() => HeldFileCase("seat-register.db");

    // ── F9: the start step runs once per process ─────────────────────────────────────────────────

    [Fact]
    public void F9_the_public_start_step_runs_once_per_data_directory_per_process()
    {
        var src = NewDir("f9src");
        MakeFile(src, "consolidation-history.db", "NONE");
        var dir = CopyDir(src, "f9");
        var (log1, _) = NewLog();
        var first = RunStartPublic(dir, log1);
        var (log2, sink2) = NewLog();
        var second = RunStartPublic(dir, log2);
        _out.WriteLine($"F9 first: {string.Join(", ", first.Select(o => o.Store + "=" + o.Result))}; second: {second.Count} outcomes");
        Assert.Contains(first, o => o.Store == "consolidation-history.db" && o.Result == "Converted");
        Assert.Empty(second);                       // no pragma read, no VACUUM
        Assert.Empty(sink2.All());
        Assert.Equal(2L, Mode(At(dir, "consolidation-history.db")));
    }

    // ── F10b: a plain file still exports, and the next start makes it INCREMENTAL ────────────────

    [Fact]
    public void F10b_a_plain_file_still_exports_its_rows_and_the_next_start_makes_it_incremental()
    {
        var dir = NewDir("f10b");
        var path = At(dir, "change-verification.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var plain = new SqliteConnection(Cs(path)))
        {
            plain.Open();
            Exec(plain, "CREATE TABLE rows_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); "
                        + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 200) "
                        + "INSERT INTO rows_t (id, v) SELECT i, 'row-' || i FROM n;");
        }
        SqliteConnection.ClearAllPools();
        var exported = Checksum(path);              // the opener exports the plain file into an encrypted one
        Assert.Equal(200L, exported.Rows);
        var (log, _) = NewLog();
        RunStart(dir, log);
        Assert.Equal(2L, Mode(path));
        Assert.Equal(exported, Checksum(path));
    }

    // ── F11: a read-only open writes no pragma ───────────────────────────────────────────────────

    [Fact]
    public void F11_a_read_only_open_of_an_existing_file_writes_nothing()
    {
        var src = NewDir("f11src");
        var path = MakeFile(src, "SQLTriage-cache.db", "NONE");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        using (var ro = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadOnly;Pooling=False"))
            Assert.Equal(0L, Scalar(ro, "PRAGMA auto_vacuum;"));
        SqliteConnection.ClearAllPools();
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    // ── S5: a file whose key fails goes down the existing refusal path, no rewrite ───────────────

    [Fact]
    public void S5_a_refused_store_is_left_as_it_is_and_the_start_goes_on()
    {
        var dir = NewDir("s5");
        var path = At(dir, "governance-history.db");
        using (var foreign = new SqliteConnection(Cs(path)))
        {
            foreign.Open();
            Exec(foreign, "PRAGMA key = 'not-the-product-key'; CREATE TABLE x (a INTEGER); INSERT INTO x VALUES (1);");
        }
        SqliteConnection.ClearAllPools();
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var src = NewDir("s5src");
        var uptimeSrc = MakeFile(src, "uptime.db", "NONE");
        Directory.CreateDirectory(Path.GetDirectoryName(At(dir, "uptime.db"))!);
        File.Copy(uptimeSrc, At(dir, "uptime.db"));
        SqliteConnection.ClearAllPools();

        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log);
        foreach (var w in sink.At(Serilog.Events.LogEventLevel.Warning)) _out.WriteLine("S5 warning: " + w);
        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == "Failed");
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Rewriting \"governance-history.db\"", StringComparison.Ordinal));
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));   // the refused file is untouched
        Assert.Equal(2L, Mode(At(dir, "uptime.db")));
    }

    // ── S7: no file, nothing run ─────────────────────────────────────────────────────────────────

    [Fact]
    public void S7_an_empty_data_directory_runs_nothing()
    {
        var dir = NewDir("s7");
        var (log, sink) = NewLog();
        var outcomes = RunStart(dir, log);
        Assert.NotEmpty(outcomes);
        Assert.All(outcomes, o => Assert.Equal("Absent", o.Result));
        Assert.Empty(Directory.GetFiles(dir));
        Assert.Empty(sink.All());
    }

    // ── S8 / S9 (fix round 1, F4): the desktop reads the host lease first; a live service keeps the rewrite ──

    private const string LeaseExe = @"C:\SQLTriage\SQLTriage.exe";
    private const int LeaseBuild = 5000;

    private static readonly MethodInfo? HostLiveMethod =
        typeof(HostRole).GetMethod("HostOfThisInstallIsLive", BindingFlags.NonPublic | BindingFlags.Static, new[] { typeof(LeaseProbeInputs) });

    /// <summary>A lease of this install (<see cref="LeaseExe"/>) in <paramref name="configDir"/>, written the way the host
    /// writes it. When <paramref name="held"/> the host lock is held the way a live host holds it (write, sharing read) by
    /// the returned stream; else the lock file exists and nobody holds it (a stale lease).</summary>
    private static FileStream? WriteLease(string configDir, int build, bool held)
    {
        Directory.CreateDirectory(configDir);
        var lease = new HostEngineLease
        {
            Pid = Environment.ProcessId + 1, HostKind = HostEngineLease.KindService, ExePath = LeaseExe, Build = build,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
        };
        File.WriteAllText(Path.Combine(configDir, HostRole.LeaseFileName), System.Text.Json.JsonSerializer.Serialize(lease));
        var lockPath = Path.Combine(configDir, HostRole.LockFileName);
        if (!held) { File.WriteAllText(lockPath, ""); return null; }
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
    }

    private static LeaseProbeInputs LeaseInputs(string configDir) =>
        new(configDir, LeaseExe, Environment.ProcessId, LeaseBuild, DateTime.UtcNow, HostRole.ProbeLockFile, () => null);

    private List<Outcome> StartWithLease(string dir, bool live, Serilog.ILogger log)
    {
        Assert.True(ConvertStoresAtStartMethod != null && ConvertStoresAtStartMethod.GetParameters().Length == 3,
            "S8/S9: ConvertStoresAtStart takes no host-lease answer: the desktop start cannot leave the rewrite to a live service");
        return Outcomes(ConvertStoresAtStartMethod!.Invoke(null, new object[] { dir, log, live }));
    }

    /// <summary>
    /// S8: a live service of this install (its lock held, its lease naming this install; the same build, or another
    /// build, which still writes these stores) → the desktop start step rewrites nothing, reads each store's pragma once
    /// and logs one Information line. Mutant MH12 (the skip removed) turns this red. Row S8b (fix round 2, GR2, ruled
    /// fail-safe): a lease of this install whose host lock cannot be probed (<c>ProbeLockFile</c> returns Unverifiable on
    /// access denied) also reads as live; mutant MH13 (Unverifiable dropped from the live set) turns that row red.
    /// </summary>
    [Theory]
    [InlineData("Verified", LeaseBuild)]
    [InlineData("BuildMismatch", LeaseBuild - 1)]
    [InlineData("Unverifiable", LeaseBuild)]   // S8b
    public void S8_a_live_service_of_this_install_leaves_every_store_to_its_own_start(string verdict, int leaseBuild)
    {
        Assert.True(HostLiveMethod != null, "S8: HostRole.HostOfThisInstallIsLive is absent: the desktop start reads no host lease");
        var src = NewDir("s8src");
        MakeFile(src, "governance-history.db", "NONE");
        MakeFile(src, "alert-history.db", "NONE");
        var dir = CopyDir(src, "s8");
        var config = Path.Combine(dir, "Config");
        var unprobeable = verdict == "Unverifiable";
        using var hostLock = WriteLease(config, leaseBuild, held: !unprobeable);
        var inputs = unprobeable ? LeaseInputs(config) with { ProbeLock = _ => LockProbe.Unverifiable } : LeaseInputs(config);
        Assert.Equal(verdict, HostRole.Evaluate(inputs).Verdict.ToString());
        var live = (bool)HostLiveMethod!.Invoke(null, new object[] { inputs })!;
        Assert.True(live, $"S8: a held lease of this install ({verdict}) must read as a live host");

        var (log, sink) = NewLog();
        var outcomes = StartWithLease(dir, live, log);
        foreach (var o in outcomes.Where(o => o.Result != "Absent")) _out.WriteLine($"S8 {verdict} {o.Store}: {o.Result}");
        foreach (var m in sink.All()) _out.WriteLine($"  [{m.Level}] {m.Message}");

        Assert.Equal(0L, Mode(At(dir, "governance-history.db")));
        Assert.Equal(0L, Mode(At(dir, "alert-history.db")));
        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == "LeftForHost");
        Assert.Contains(outcomes, o => o.Store == "alert-history.db" && o.Result == "LeftForHost");
        Assert.DoesNotContain(outcomes, o => o.Result == "Converted");
        var info = Assert.Single(sink.At(Serilog.Events.LogEventLevel.Information));
        Assert.Contains("The service of this install is running; it rewrites the stores at its own start.", info, StringComparison.Ordinal);
        Assert.DoesNotContain(sink.All(), m => m.Message.Contains("Rewrit", StringComparison.Ordinal));
        Assert.Empty(sink.At(Serilog.Events.LogEventLevel.Warning));
    }

    /// <summary>
    /// S9: no lease, or a stale one (the lease's own staleness rule: no live process holds the host lock) → not a live
    /// host, and the desktop start step rewrites as before. Mutant MH12b (any lease reads as live) turns this red.
    /// </summary>
    [Theory]
    [InlineData("NoLease")]
    [InlineData("NotHeld")]
    public void S9_no_live_service_lets_the_desktop_start_rewrite(string verdict)
    {
        Assert.True(HostLiveMethod != null, "S9: HostRole.HostOfThisInstallIsLive is absent");
        var src = NewDir("s9src");
        MakeFile(src, "governance-history.db", "NONE");
        var dir = CopyDir(src, "s9");
        var config = Path.Combine(dir, "Config");
        if (verdict == "NotHeld") WriteLease(config, LeaseBuild, held: false)?.Dispose();
        else Directory.CreateDirectory(config);
        var inputs = LeaseInputs(config);
        Assert.Equal(verdict, HostRole.Evaluate(inputs).Verdict.ToString());
        var live = (bool)HostLiveMethod!.Invoke(null, new object[] { inputs })!;
        Assert.False(live, $"S9: {verdict} must not read as a live host");

        var (log, _) = NewLog();
        var outcomes = StartWithLease(dir, live, log);
        Assert.Contains(outcomes, o => o.Store == "governance-history.db" && o.Result == "Converted");
        Assert.Equal(2L, Mode(At(dir, "governance-history.db")));
    }

    // ── PM1: the start step looks for each store where its own opener puts it ────────────────────

    /// <summary>
    /// PM1 (Builder STOP rows, P-MAP): for every <see cref="SqliteCipherHelper.RuledStoreNames"/> entry,
    /// <c>StorePathAtStart(root, name)</c> equals the path the store's own opener builds from the same base directory.
    /// STRUCTURE (CLAUDE.md generation rule 2(b)): the openers' paths are read from the Roslyn syntax tree of the product
    /// source, every <c>Path.Combine(&lt;base directory&gt;, "folder"..., "&lt;store&gt;.db")</c> whose first argument is
    /// <c>AppContext.BaseDirectory</c> / <c>AppDomain.CurrentDomain.BaseDirectory</c> (directly, through <c>??</c>, or through
    /// a local holding one) and whose last argument is a ruled name (a literal or a const field). Every ruled name must have
    /// at least one such opener. Mutant MH9 (one store's folder emptied in the registry) turns this red.
    /// </summary>
    [Fact]
    public void PM1_every_registry_store_starts_at_the_path_its_own_opener_builds()
    {
        var root = Path.Combine(Path.GetTempPath(), "pm1-install-root");   // a name only: nothing is created
        var openers = OpenerPathsFromSource();
        var problems = new List<string>();
        foreach (var name in SqliteCipherHelper.RuledStoreNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (!openers.TryGetValue(name, out var sites) || sites.Count == 0)
            {
                problems.Add($"{name}: no opener builds its path from the base directory (the scan found no Path.Combine for it)");
                continue;
            }
            foreach (var (site, folder) in sites)
            {
                if (folder == null) { problems.Add($"{name}: the opener at {site} has a folder argument that is not a literal"); continue; }
                var expected = Path.Combine(new[] { root }.Concat(folder).Append(name).ToArray());
                if (StorePathAtStartMethod == null)
                {
                    problems.Add($"{name}: this build has no start step, so nothing looks for the file at {expected} ({site})");
                    continue;
                }
                var actual = (string)StorePathAtStartMethod.Invoke(null, new object[] { root, name })!;
                _out.WriteLine($"PM1 {name}: opener {site} -> {Path.GetRelativePath(root, expected)}; start step -> {Path.GetRelativePath(root, actual)}");
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{name}: the start step looks at {Path.GetRelativePath(root, actual)}, its opener ({site}) builds {Path.GetRelativePath(root, expected)}");
            }
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Ruled store name -> every (site, folder parts) of a <c>Path.Combine</c> rooted at the base directory in the
    /// product source (folder null when a middle argument is not a literal). SqliteCipherHelper.cs is skipped: it holds the
    /// registry this compares against.</summary>
    private static Dictionary<string, List<(string Site, string[]? Folder)>> OpenerPathsFromSource()
    {
        var ruled = new HashSet<string>(SqliteCipherHelper.RuledStoreNames, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, List<(string, string[]?)>>(StringComparer.OrdinalIgnoreCase);
        var repo = RawPassedScan.RepoRoot();
        var parsed = 0;
        foreach (var file in RawPassedScan.SourceFiles(repo).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            if (Path.GetFileName(file).Equals("SqliteCipherHelper.cs", StringComparison.OrdinalIgnoreCase)) continue;
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            parsed++;
            foreach (var inv in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Combine" } ma) continue;
                var receiver = ma.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                    _ => null,
                };
                if (receiver != "Path") continue;
                var args = inv.ArgumentList.Arguments;
                if (args.Count < 2) continue;
                var name = StringValue(args[args.Count - 1].Expression);
                if (name == null || !ruled.Contains(name)) continue;
                if (!IsBaseDirectory(args[0].Expression, 0)) continue;
                string[]? folder = new string[args.Count - 2];
                for (var i = 1; i < args.Count - 1; i++)
                {
                    var part = StringValue(args[i].Expression);
                    if (part == null) { folder = null; break; }
                    folder[i - 1] = part;
                }
                var site = Path.GetRelativePath(repo.FullName, file) + ":" + (inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                if (!result.TryGetValue(name, out var list)) result[name] = list = new List<(string, string[]?)>();
                list.Add((site, folder));
            }
        }
        Assert.True(parsed >= 100, $"the scan parsed only {parsed} product source files: it is not reading the tree");
        return result;
    }

    /// <summary>A string literal's value, or the literal initialiser of a field of that name in the enclosing type
    /// (e.g. ChangeVerificationStore.FileName); null otherwise.</summary>
    private static string? StringValue(ExpressionSyntax e)
    {
        if (e is LiteralExpressionSyntax lit) return lit.Token.Value as string;
        if (e is IdentifierNameSyntax id)
        {
            var type = e.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
            var v = type?.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
                .FirstOrDefault(d => d.Identifier.ValueText == id.Identifier.ValueText);
            return v?.Initializer?.Value is LiteralExpressionSyntax l ? l.Token.Value as string : null;
        }
        return null;
    }

    /// <summary>True when <paramref name="e"/> is the application's base directory: a <c>.BaseDirectory</c> member, the
    /// right side of <c>??</c> (the default when no folder is passed in), or a local initialised to one.</summary>
    private static bool IsBaseDirectory(ExpressionSyntax e, int depth)
    {
        if (depth > 4) return false;
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return IsBaseDirectory(p.Expression, depth + 1);
            case MemberAccessExpressionSyntax m: return m.Name.Identifier.ValueText == "BaseDirectory";
            case BinaryExpressionSyntax b when b.OperatorToken.ValueText == "??": return IsBaseDirectory(b.Right, depth + 1);
            case IdentifierNameSyntax id:
                var member = e.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
                var local = member?.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .FirstOrDefault(d => d.Identifier.ValueText == id.Identifier.ValueText);
                return local?.Initializer != null && IsBaseDirectory(local.Initializer.Value, depth + 1);
            default: return false;
        }
    }

    // ── S1 (the start order, read from the IL) is StoreFormatStartOrderCensusTests: a census class of its own, so this
    //    class reads no product IL (ProductCountGuardCensusTests).

    // ── P1: a prune in each store gives its pages back ───────────────────────────────────────────

    private static void SetField(object o, string name, object? value)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) { f.SetValue(o, value); return; }
        }
        throw new InvalidOperationException($"{o.GetType().Name} has no field {name}");
    }

    private static object NullLoggerFor(Type t) =>
        typeof(NullLogger<>).MakeGenericType(t).GetField("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>A store object built without its constructor (its constructor hard-codes the install folder), pointed at
    /// <paramref name="path"/>; its own schema method creates its real tables.</summary>
    private static object Unbuilt(Type t, string path, params (string Field, object Value)[] fields)
    {
        var o = RuntimeHelpers.GetUninitializedObject(t);
        SetField(o, "_connectionString", $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared");
        SetField(o, "_logger", NullLoggerFor(t));
        foreach (var (f, v) in fields) SetField(o, f, v);
        var init = t.GetMethod("InitializeSchema", BindingFlags.Instance | BindingFlags.NonPublic);
        init?.Invoke(o, null);
        return o;
    }

    private static object? Call(object o, string method, params object[] args)
    {
        var m = o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(x => x.Name == method && x.GetParameters().Length == args.Length);
        var r = m.Invoke(o, args);
        if (r is Task t) t.GetAwaiter().GetResult();
        return r;
    }

    /// <summary>Fills <paramref name="table"/> with old rows shaped from its own column list: TEXT gets an old ISO date
    /// with a row suffix and padding (so every date filter matches and every TEXT key differs), numbers get the row number,
    /// BLOB gets 200 random bytes; <paramref name="overrides"/> pin a column's value.</summary>
    private static void Fill(string path, string table, int rows, IReadOnlyDictionary<string, object>? overrides = null)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared");
        var cols = new List<(string Name, string Type, bool Pk)>();
        using (var info = c.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var r = info.ExecuteReader();
            while (r.Read()) cols.Add((r.GetString(1), r.GetString(2).ToUpperInvariant(), r.GetInt32(5) > 0));
        }
        Assert.True(cols.Count > 0, $"{table} does not exist in {Path.GetFileName(path)}");
        // Only a single INTEGER PRIMARY KEY is the rowid (left to SQLite); a column of a composite key is filled.
        var rowid = cols.Count(x => x.Pk) == 1 ? cols.FirstOrDefault(x => x.Pk && x.Type == "INTEGER").Name : null;
        var use = cols.Where(x => x.Name != rowid).ToList();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {table} ({string.Join(",", use.Select(x => x.Name))}) VALUES ({string.Join(",", use.Select((_, k) => "$p" + k))});";
        var ps = use.Select((_, k) => cmd.Parameters.Add(new SqliteParameter("$p" + k, null))).ToList();
        var rnd = new Random(7);
        for (var i = 0; i < rows; i++)
        {
            for (var k = 0; k < use.Count; k++)
            {
                var (name, type, _) = use[k];
                if (overrides != null && overrides.TryGetValue(name, out var ov)) ps[k].Value = ov;
                else if (type.Contains("INT")) ps[k].Value = i;
                else if (type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB")) ps[k].Value = i * 1.0;
                else if (type.Contains("BLOB")) { var b = new byte[200]; rnd.NextBytes(b); ps[k].Value = b; }
                else ps[k].Value = $"2000-01-01T00:00:00.0000000Z|{i}|" + new string('x', 160);
            }
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static (long Pages, long Free) Shape(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared");
        return (Scalar(c, "PRAGMA page_count;"), Scalar(c, "PRAGMA freelist_count;"));
    }

    /// <summary>The D3 prune-site list (critic C23), each a real store method on a fresh file this build made.</summary>
    public static IEnumerable<object[]> PruneSites() => new[]
    {
        new object[] { "AlertHistoryService.PurgeOldRecords" },
        new object[] { "BlockingHistoryService.PurgeOldRecords" },
        new object[] { "ScheduledTaskHistoryService.PurgeOldRecords" },
        new object[] { "ConsolidationHistoryStore.PurgeOlderThan" },
        new object[] { "MissingIndexHistoryStore.PurgeOlderThan" },
        new object[] { "ServerConfigBaselineService.PurgeOldBaselines" },
        new object[] { "AcceptedFindingsService.PruneExpired" },
        new object[] { "liveQueriesCacheStore.ReclaimFreePagesAsync" },
        new object[] { "GovernanceHistoryService.PurgeOldRecords" },
        new object[] { "HistoricalPerformanceService.PurgeAsync" },
        new object[] { "WaitStatsHistoryService.PurgeOld" },
    };

    [Theory]
    [MemberData(nameof(PruneSites))]
    public void P1_a_prune_gives_its_pages_back_to_the_disk(string site)
    {
        var dir = NewDir("p1");
        const int Rows = 1200;
        string path;
        Action prune;
        var disposables = new List<IDisposable>();
        try
        {
            switch (site)
            {
                case "AlertHistoryService.PurgeOldRecords":
                {
                    path = Path.Combine(dir, "alert-history.db");
                    var s = Unbuilt(typeof(AlertHistoryService), path, ("_retentionDays", 30));
                    Fill(path, "alert_history", Rows, new Dictionary<string, object> { ["status"] = "Resolved" });
                    prune = () => Call(s, "PurgeOldRecords", 30);
                    break;
                }
                case "BlockingHistoryService.PurgeOldRecords":
                {
                    path = Path.Combine(dir, "blocking-history.db");
                    var s = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, 30, path);
                    disposables.Add(s);
                    Fill(path, "blocking_events", Rows);
                    Fill(path, "deadlock_events", Rows / 4);
                    prune = () => Call(s, "PurgeOldRecords");
                    break;
                }
                case "ScheduledTaskHistoryService.PurgeOldRecords":
                {
                    path = Path.Combine(dir, "scheduled-task-history.db");
                    var s = Unbuilt(typeof(ScheduledTaskHistoryService), path, ("_retentionDays", 90));
                    Fill(path, "task_executions", Rows);
                    prune = () => Call(s, "PurgeOldRecords");
                    break;
                }
                case "ConsolidationHistoryStore.PurgeOlderThan":
                {
                    path = Path.Combine(dir, "consolidation-history.db");
                    var s = Unbuilt(typeof(SQLTriage.Data.Services.Capacity.ConsolidationHistoryStore), path);
                    Fill(path, "consolidation_samples", Rows);
                    prune = () => Call(s, "PurgeOlderThan", 30);
                    break;
                }
                case "MissingIndexHistoryStore.PurgeOlderThan":
                {
                    path = Path.Combine(dir, "missing-index-history.db");
                    var s = new MissingIndexHistoryStore(NullLogger<MissingIndexHistoryStore>.Instance, path);
                    Fill(path, "missing_index_history", Rows);
                    prune = () => Call(s, "PurgeOlderThan", 30);
                    break;
                }
                case "ServerConfigBaselineService.PurgeOldBaselines":
                {
                    path = Path.Combine(dir, "server-config-baselines.db");
                    var s = new ServerConfigBaselineService(NullLogger<ServerConfigBaselineService>.Instance, dbPath: path);
                    var srv = new Dictionary<string, object> { ["server_name"] = "SRV" };
                    Fill(path, "server_config_baselines", Rows, srv);
                    Fill(path, "server_surface_area_baselines", Rows / 2, srv);
                    prune = () => Call(s, "PurgeOldBaselines", "SRV");
                    break;
                }
                case "AcceptedFindingsService.PruneExpired":
                {
                    path = Path.Combine(dir, "check-baselines.db");
                    var s = new AcceptedFindingsService(NullLogger<AcceptedFindingsService>.Instance, dbPath: path);
                    disposables.Add(s);
                    Fill(path, "accepted_findings", Rows, new Dictionary<string, object> { ["expires_at"] = "2000-01-02T00:00:00.0000000Z" });
                    prune = () => Call(s, "PruneExpired");
                    break;
                }
                case "liveQueriesCacheStore.ReclaimFreePagesAsync":
                {
                    path = Path.Combine(dir, "SQLTriage-cache.db");
                    var s = RuntimeHelpers.GetUninitializedObject(typeof(SQLTriage.Data.Caching.liveQueriesCacheStore));
                    SetField(s, "_connectionString", $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared");
                    SetField(s, "_globalWriteLock", new SemaphoreSlim(1, 1));
                    using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared"))
                        Exec(c, "CREATE TABLE evicted (id INTEGER PRIMARY KEY, v BLOB);");
                    Fill(path, "evicted", Rows);
                    // The cache's evictions are DELETEs (allow-listed in the census); the store then reclaims.
                    prune = () =>
                    {
                        using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared"))
                            Exec(c, "DELETE FROM evicted;");
                        Call(s, "ReclaimFreePagesAsync");
                    };
                    break;
                }
                case "GovernanceHistoryService.PurgeOldRecords":
                {
                    path = Path.Combine(dir, "governance-history.db");
                    var s = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
                    disposables.Add(s);
                    Fill(path, "governance_history", Rows / 3);
                    Fill(path, "compliance_history", Rows / 3);
                    Fill(path, "check_results", Rows / 3);
                    prune = () => Call(s, "PurgeOldRecords");
                    break;
                }
                case "HistoricalPerformanceService.PurgeAsync":
                {
                    path = Path.Combine(dir, "governance-history.db");
                    var s = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path);
                    disposables.Add(s);
                    Fill(path, "wait_stats_hourly", Rows / 2);
                    Fill(path, "wait_stats_daily", Rows / 2);
                    prune = () => Call(s, "PurgeAsync", DateTime.UtcNow, CancellationToken.None);
                    break;
                }
                case "WaitStatsHistoryService.PurgeOld":
                {
                    path = Path.Combine(dir, "governance-history.db");
                    var s = Unbuilt(typeof(WaitStatsHistoryService), path, ("_retentionDays", 14));
                    Fill(path, "wait_stats_history", Rows);
                    prune = () => Call(s, "PurgeOld");
                    break;
                }
                default: throw new ArgumentOutOfRangeException(nameof(site), site, null);
            }

            var before = Shape(path);
            prune();
            var after = Shape(path);
            _out.WriteLine($"P1 {site}: page_count {before.Pages} -> {after.Pages}, freelist {before.Free} -> {after.Free}, auto_vacuum {Mode(path)}");
            Assert.True(after.Free == 0, $"P1 {site}: {after.Free} free pages left inside the file after the prune");
            Assert.True(after.Pages < before.Pages, $"P1 {site}: the file did not shrink ({before.Pages} -> {after.Pages} pages)");
        }
        finally
        {
            foreach (var d in disposables) try { d.Dispose(); } catch { /* test cleanup */ }
        }
    }

    // ── S29 (lane wait-history-five-minute-sums, gate G2): governance-history.db's own purge returns its pages through the
    // guarded batches, like the wait-history purges on the same file (invariant at SqliteIncrementalVacuum).

    [Fact]
    public void S29_the_governance_history_purge_defers_its_page_return_when_the_disk_is_short_and_returns_it_later()
    {
        var dir = NewDir("s29");
        var path = Path.Combine(dir, "governance-history.db");
        using var s = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
        Fill(path, "governance_history", 400);
        Fill(path, "compliance_history", 400);
        Fill(path, "check_results", 400);
        var before = Shape(path);

        // Free disk = the margin alone: the first batch needs its pages on top of it, so the return is deferred.
        s.FreeDiskProbe = _ => SqliteCipherHelper.ConvertDiskMarginBytes;
        Call(s, "PurgeOldRecords");
        var deferred = Shape(path);
        _out.WriteLine($"S29 short disk: page_count {before.Pages} -> {deferred.Pages}, freelist {before.Free} -> {deferred.Free}");
        Assert.True(deferred.Free > 0, "the purge freed no page, or returned them with the disk short (one unbounded pass)");
        Assert.Equal(before.Pages, deferred.Pages);

        // The disk has room again: the next purge returns them.
        s.FreeDiskProbe = null;
        Call(s, "PurgeOldRecords");
        var after = Shape(path);
        _out.WriteLine($"S29 room: page_count {deferred.Pages} -> {after.Pages}, freelist {deferred.Free} -> {after.Free}");
        Assert.Equal(0L, after.Free);
        Assert.True(after.Pages < deferred.Pages);
    }
}
