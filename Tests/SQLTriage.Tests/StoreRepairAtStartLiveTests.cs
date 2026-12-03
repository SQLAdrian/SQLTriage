/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Data.Sqlite;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// BOX HARNESS for the start step's page-return test and repair (lane governance-history-repair-at-start, 2026-11-18;
/// unit rows: <c>StoreRepairAtStartTests</c>). It runs the start step on COPIES of a real, encrypted
/// <c>governance-history.db</c> whose free-list pointer map is damaged: the header reads auto_vacuum 2, the file holds
/// free pages, and <c>PRAGMA incremental_vacuum</c> fails with SQLite error 11 on every purge.
///
/// <para>Rows: P0 (the purge helper on a fresh copy: error code, seconds of the test), D1 + E1 + L1 (the start step
/// repairs the copy, rows kept, a purge then returns its pages; the copy is encrypted, so every open is through
/// <c>OpenEncrypted</c>), L2 (the same with a 1 s busy wait), H3 (a large, sound free list is returned without a rewrite),
/// H3b (a copy of another store), D5 (the process is killed during the rewrite).</para>
///
/// <para>INVOCATION (every variable is a path; nothing here runs unarmed):</para>
/// <list type="bullet">
/// <item><c>SQLT_GHR_COPY</c>: a folder holding a pristine COPY of <c>governance-history.db</c> with its <c>-wal</c> and
/// <c>-shm</c>. It is never opened in place: each test copies the three files to a new folder first.</item>
/// <item><c>SQLT_GHR_KEYFILE</c>: the DPAPI-wrapped cipher key file of the install the copy came from (its
/// <c>config/.sqlite-cipher-key</c>). Read only. It is unwrapped in memory (machine scope, the product's entropy) and set
/// as this process's key before the first open. The key is never written, printed or logged.</item>
/// <item><c>SQLT_GHR_SCRATCH</c> (optional): where the per-test copies and the per-test log files go. Default: the
/// temp folder.</item>
/// <item><c>SQLT_GHR_D5_KILL_AFTER_MS</c> (optional, default 2000): how long after the "Repairing" line D5 kills its
/// child process.</item>
/// </list>
///
/// <para>Run the harness alone, with a filter on this class only. While armed it sets the process-wide cipher key,
/// so other store tests in the same process would open their files under the install's key.</para>
///
/// <para>Each test refuses a path under a service install folder: a live store is never opened by this class.</para>
/// </summary>
public sealed class StoreRepairAtStartLiveTests : IDisposable
{
    private const string CopyVar = "SQLT_GHR_COPY";
    private const string KeyFileVar = "SQLT_GHR_KEYFILE";
    private const string ScratchVar = "SQLT_GHR_SCRATCH";
    private const string D5DirVar = "SQLT_GHR_D5_DIR";
    private const string D5KillAfterVar = "SQLT_GHR_D5_KILL_AFTER_MS";
    private const string Store = "governance-history.db";

    /// <summary>The repaired copy is under this size: the measuring lane's full VACUUM of the same file gave 378.0 MB
    /// (meta evidence/service-heavy-collectors-cadence-and-history-size-2026-11-17; brief ruling C5).</summary>
    private const long RepairedCeilingBytes = 400L * 1024 * 1024;

    private static readonly FieldInfo HexKeyField =
        typeof(SqliteCipherHelper).GetField("_hexKey", BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly ITestOutputHelper _out;
    private readonly List<string> _dirs = new();
    private string? _previousKey;
    private bool _armed;
    private string _scratch = "";
    private string _logFile = "";

    public StoreRepairAtStartLiveTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (_armed) HexKeyField.SetValue(null, _previousKey);
        foreach (var d in _dirs)
            try { Directory.Delete(d, recursive: true); } catch { /* scratch; the log names it */ }
    }

    // ── arming, copies, log ──────────────────────────────────────────────────────────────────────

    private static void RefuseLivePath(string path)
    {
        var full = Path.GetFullPath(path);
        Assert.False(full.Contains("SQLTriage-Service", StringComparison.OrdinalIgnoreCase),
            $"REFUSED: {full} is under a service install folder. This harness opens copies only.");
    }

    /// <summary>Checks the arming variable, sets this process's cipher key from the key file (in memory only) and
    /// opens the test's log file. Returns the folder of the pristine copy.</summary>
    private string Arm(string test)
    {
        var copy = LiveFactAttribute.RequireArmed(CopyVar);
        RefuseLivePath(copy);
        var keyFile = Environment.GetEnvironmentVariable(KeyFileVar);
        Assert.False(string.IsNullOrWhiteSpace(keyFile), $"{KeyFileVar} must name the wrapped cipher key file of the install the copy came from.");
        _scratch = Environment.GetEnvironmentVariable(ScratchVar) is { Length: > 0 } s ? s : Path.GetTempPath();
        RefuseLivePath(_scratch);
        Directory.CreateDirectory(_scratch);
        _logFile = Path.Combine(_scratch, $"{test}-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        // The key: unwrapped as SqliteCipherHelper.LoadOrGenerateHexKey does, held in memory, never written or logged.
        var raw = ProtectedData.Unprotect(File.ReadAllBytes(keyFile!),
            System.Text.Encoding.UTF8.GetBytes("SQLTriage.SqliteCipher.v1"), DataProtectionScope.LocalMachine);
        Assert.True(raw.Length == 32, "the key file did not unwrap to a 32-byte key");
        _previousKey = (string?)HexKeyField.GetValue(null);
        HexKeyField.SetValue(null, Convert.ToHexString(raw));
        Array.Clear(raw);
        _armed = true;

        Say($"=== {test} at {DateTime.Now:yyyy-MM-dd HH:mm:ss} (pid {Environment.ProcessId}) ===");
        Say($"product assembly: {typeof(SqliteCipherHelper).Assembly.Location}");
        Say($"available physical memory: {AvailableMemory() / (1024 * 1024)} MB; free disk on the scratch volume: {FreeDisk(_scratch) / (1024 * 1024)} MB");
        return copy;
    }

    private void Say(string line)
    {
        _out.WriteLine(line);
        if (_logFile.Length > 0) File.AppendAllText(_logFile, line + Environment.NewLine);
    }

    /// <summary>A new folder under the scratch root holding ONLY <paramref name="store"/> and its sidecars, copied from
    /// the pristine folder.</summary>
    private string FreshCopy(string pristine, string tag, string store = Store, bool keep = false)
    {
        var dir = Path.Combine(_scratch, $"{tag}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        if (!keep) _dirs.Add(dir);
        var sw = Stopwatch.StartNew();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var from = Path.Combine(pristine, store + suffix);
            if (File.Exists(from)) File.Copy(from, Path.Combine(dir, store + suffix));
        }
        Say($"copied {store} (+ sidecars) to {dir} in {sw.Elapsed.TotalSeconds:F1} s: {Sizes(dir, store)}");
        return dir;
    }

    private static string Sizes(string dir, string store)
    {
        long Len(string suffix) { var f = new FileInfo(Path.Combine(dir, store + suffix)); return f.Exists ? f.Length : 0; }
        return $"db {Len("")} bytes, wal {Len("-wal")} bytes";
    }

    private static long WalBytes(string dir, string store)
    {
        var f = new FileInfo(Path.Combine(dir, store + "-wal"));
        return f.Exists ? f.Length : 0;
    }

    private static SqliteConnection Open(string dir, string store = Store) =>
        SqliteCipherHelper.OpenEncrypted($"Data Source={Path.Combine(dir, store)};Mode=ReadWrite;Pooling=False");

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? -1 : Convert.ToInt64(v);
    }

    private static string Text(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        cmd.ExecuteNonQuery();
    }

    /// <summary>The row count of every table, by name.</summary>
    private static SortedDictionary<string, long> RowCounts(SqliteConnection c)
    {
        var names = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) names.Add(r.GetString(0));
        }
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var n in names) counts[n] = Scalar(c, $"SELECT count(*) FROM \"{n.Replace("\"", "\"\"")}\";");
        return counts;
    }

    private static string Show(SortedDictionary<string, long> counts) =>
        string.Join(", ", counts.Select(kv => kv.Key + "=" + kv.Value));

    private sealed class CapturingSink : Serilog.Core.ILogEventSink
    {
        private readonly List<(Serilog.Events.LogEventLevel Level, string Message)> _events = new();
        private readonly Action<string>? _onMessage;
        public CapturingSink(Action<string>? onMessage = null) => _onMessage = onMessage;
        public void Emit(Serilog.Events.LogEvent e)
        {
            var m = e.RenderMessage();
            lock (_events) _events.Add((e.Level, m));
            _onMessage?.Invoke(m);
        }
        public List<(Serilog.Events.LogEventLevel Level, string Message)> All() { lock (_events) return _events.ToList(); }
    }

    private static (Serilog.ILogger Log, CapturingSink Sink) NewLog(Action<string>? onMessage = null)
    {
        var sink = new CapturingSink(onMessage);
        return (new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger(), sink);
    }

    // The start step's own probes (private in the product), so a seam run uses the real guards.
    private static readonly MethodInfo FreeDiskMethod =
        typeof(SqliteCipherHelper).GetMethod("FreeDiskBytes", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo AvailableMemoryMethod =
        typeof(SqliteCipherHelper).GetMethod("AvailablePhysicalMemoryBytes", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static long FreeDisk(string path) => (long)FreeDiskMethod.Invoke(null, new object[] { path })!;
    private static long AvailableMemory() => (long)AvailableMemoryMethod.Invoke(null, null)!;

    /// <summary>One start over <paramref name="dir"/> through the seam, with the real guards. Logs every outcome and
    /// every log line; returns the outcome of <paramref name="store"/>.</summary>
    private (string Result, long BytesBefore, long BytesAfter, double Seconds, List<(Serilog.Events.LogEventLevel Level, string Message)> Lines)
        Start(string dir, string label, int busySeconds = 30, string store = Store, bool publicEntry = false)
    {
        SqliteConnection.ClearAllPools();
        var (log, sink) = NewLog();
        var wall = Stopwatch.StartNew();
        var outcomes = publicEntry
            ? SqliteCipherHelper.ConvertStoresAtStart(dir, log)
            : SqliteCipherHelper.ConvertStores(dir, log, FreeDisk, AvailableMemory, busySeconds);
        wall.Stop();
        var lines = sink.All();
        foreach (var o in outcomes.Where(o => o.Result.ToString() != "Absent"))
            Say($"{label}: outcome {o.Store}: {o.Result} bytes {o.BytesBefore} -> {o.BytesAfter}, {o.Seconds:F2} s");
        foreach (var l in lines) Say($"{label}: log [{l.Level}] {l.Message}");
        Say($"{label}: the whole start step took {wall.Elapsed.TotalSeconds:F2} s ({(publicEntry ? "ConvertStoresAtStart" : $"ConvertStores, busySeconds {busySeconds}")}); after: {Sizes(dir, store)}");
        var mine = outcomes.Single(o => string.Equals(o.Store, store, StringComparison.OrdinalIgnoreCase));
        return (mine.Result.ToString(), mine.BytesBefore, mine.BytesAfter, mine.Seconds, lines);
    }

    /// <summary>The page-return test, as a purge would meet it: runs the one helper. Returns (threw, SQLite error code,
    /// extended code, error text, seconds, pages returned, free pages after).</summary>
    private (bool Threw, int Code, int Extended, string Text, double Seconds, long Returned, long FreeAfter) RunHelper(SqliteConnection c)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            c.DefaultTimeout = 0;
            var returned = SqliteIncrementalVacuum.Run(c);
            sw.Stop();
            return (false, 0, 0, "", sw.Elapsed.TotalSeconds, returned, Scalar(c, "PRAGMA freelist_count;"));
        }
        catch (SqliteException ex)
        {
            sw.Stop();
            return (true, ex.SqliteErrorCode, ex.SqliteExtendedErrorCode, ex.Message, sw.Elapsed.TotalSeconds, 0, Scalar(c, "PRAGMA freelist_count;"));
        }
    }

    // ── P0: the purge helper on a fresh copy (the premise, and the seconds of the test) ───────────

    [LiveFact(CopyVar)]
    public void P0_the_purge_helper_fails_with_error_11_on_a_fresh_copy()
    {
        var pristine = Arm("P0");
        var dir = FreshCopy(pristine, "p0");
        using var c = Open(dir);
        var bytes = new FileInfo(Path.Combine(dir, Store)).Length;
        var mode = Scalar(c, "PRAGMA auto_vacuum;");
        var free = Scalar(c, "PRAGMA freelist_count;");
        Say($"P0/E1: opened through OpenEncrypted; cipher_version '{Text(c, "PRAGMA cipher_version;")}', journal_mode {Text(c, "PRAGMA journal_mode;")}, "
            + $"page_size {Scalar(c, "PRAGMA page_size;")}, page_count {Scalar(c, "PRAGMA page_count;")}, auto_vacuum {mode}, freelist_count {free}");
        var h = RunHelper(c);
        Say($"P0: SqliteIncrementalVacuum.Run: threw={h.Threw}, SqliteErrorCode={h.Code}, extended={h.Extended}, text='{h.Text}', "
            + $"{h.Seconds:F2} s ({h.Seconds / (bytes / (100.0 * 1024 * 1024)):F3} s per 100 MB), pages returned {h.Returned}, freelist_count after {h.FreeAfter}");
        Assert.Equal(2L, mode);
        Assert.True(free > 0, "the copy holds no free page: it is not the damaged shape");
        Assert.True(h.Threw && h.Code == 11, $"the purge helper did not fail with SQLite error 11 on the copy (threw={h.Threw}, code={h.Code})");
    }

    // ── D1 + E1 + L1: the real start step repairs the copy ───────────────────────────────────────

    [LiveFact(CopyVar)]
    public void D1_the_start_step_repairs_the_copy_and_a_purge_then_returns_its_pages()
    {
        var pristine = Arm("D1");
        var dir = FreshCopy(pristine, "d1");
        var path = Path.Combine(dir, Store);
        SortedDictionary<string, long> before;
        long freeBefore, bytesBefore;
        using (var c = Open(dir))
        {
            freeBefore = Scalar(c, "PRAGMA freelist_count;");
            Say($"D1/E1: before the start: auto_vacuum {Scalar(c, "PRAGMA auto_vacuum;")}, freelist_count {freeBefore}, cipher_version '{Text(c, "PRAGMA cipher_version;")}'");
            var sw = Stopwatch.StartNew();
            before = RowCounts(c);
            Say($"D1: row counts before ({sw.Elapsed.TotalSeconds:F1} s): {Show(before)}");
        }
        SqliteConnection.ClearAllPools();
        bytesBefore = new FileInfo(path).Length;

        // The real entry point, with the real guards (once per data directory per process: this folder is new).
        var start = Start(dir, "D1", publicEntry: true);

        using var after = Open(dir);
        var freeAfter = Scalar(after, "PRAGMA freelist_count;");
        var modeAfter = Scalar(after, "PRAGMA auto_vacuum;");
        var bytesAfter = new FileInfo(path).Length;
        Say($"D1: RESULT {start.Result}; freelist_count {freeBefore} -> {freeAfter}; auto_vacuum {modeAfter}; file {bytesBefore} -> {bytesAfter} bytes");
        if (start.Seconds > 0)
            Say($"D1/L1: the rewrite took {start.Seconds:F2} s = {start.Seconds / (bytesBefore / (100.0 * 1024 * 1024)):F2} s per 100 MB of the file before");

        Assert.Equal("Repaired", start.Result);
        Assert.Equal(0L, freeAfter);
        Assert.Equal(2L, modeAfter);
        Assert.True(bytesAfter < RepairedCeilingBytes, $"the repaired copy is {bytesAfter} bytes, expected under {RepairedCeilingBytes}");

        var counts = RowCounts(after);
        Say($"D1: row counts after: {Show(counts)}");
        Assert.Equal(Show(before), Show(counts));
        var integrity = Text(after, "PRAGMA integrity_check;");
        Say($"D1: integrity_check after the repair: {integrity}");
        Assert.Equal("ok", integrity);

        // A purge now gives its pages back: delete rows from the largest table, then the one helper.
        var largest = counts.OrderByDescending(kv => kv.Value).First().Key;
        Exec(after, $"DELETE FROM \"{largest}\" WHERE rowid IN (SELECT rowid FROM \"{largest}\" LIMIT 50000);");
        var freed = Scalar(after, "PRAGMA freelist_count;");
        var h = RunHelper(after);
        Say($"D1: purge of 50000 rows of {largest}: freelist_count {freed}; helper threw={h.Threw} code={h.Code}, pages returned {h.Returned}, "
            + $"freelist_count after {h.FreeAfter}, {h.Seconds:F2} s");
        Assert.True(freed > 0, "the delete left no free page, so the purge proves nothing");
        Assert.False(h.Threw, $"the purge helper still fails after the repair (code {h.Code})");
        Assert.Equal(freed, h.Returned);
        Assert.Equal(0L, h.FreeAfter);
    }

    // ── L2: the repair completes with a 1 s busy wait ────────────────────────────────────────────

    [LiveFact(CopyVar)]
    public void L2_the_repair_completes_with_a_one_second_busy_wait()
    {
        var pristine = Arm("L2");
        var dir = FreshCopy(pristine, "l2");
        var start = Start(dir, "L2", busySeconds: 1);
        using var c = Open(dir);
        Say($"L2: RESULT {start.Result} with busySeconds 1; the rewrite took {start.Seconds:F2} s; freelist_count after {Scalar(c, "PRAGMA freelist_count;")}");
        Assert.Equal("Repaired", start.Result);
        Assert.Equal(0L, Scalar(c, "PRAGMA freelist_count;"));
    }

    // ── H3: a large, sound free list is returned by the test, with no rewrite ────────────────────

    [LiveFact(CopyVar)]
    public void H3_a_large_sound_free_list_is_returned_without_a_rewrite()
    {
        var pristine = Arm("H3");
        var dir = FreshCopy(pristine, "h3");
        var path = Path.Combine(dir, Store);
        var first = Start(dir, "H3 (first start, repair)");
        Assert.Equal("Repaired", first.Result);

        long free;
        using (var c = Open(dir))
        {
            var largest = RowCounts(c).OrderByDescending(kv => kv.Value).First();
            var sw = Stopwatch.StartNew();
            Exec(c, $"DELETE FROM \"{largest.Key}\";");
            free = Scalar(c, "PRAGMA freelist_count;");
            Say($"H3: bulk delete of {largest.Value} rows of {largest.Key} in {sw.Elapsed.TotalSeconds:F1} s: freelist_count {free} of page_count {Scalar(c, "PRAGMA page_count;")}");
        }
        SqliteConnection.ClearAllPools();
        Assert.True(free > 1000, $"the bulk delete left {free} free pages: not a large free list");
        var bytesBefore = new FileInfo(path).Length;

        // An idle connection stays open across the start, so the -wal file is still there to measure when it ends.
        using var watcher = Open(dir);
        var second = Start(dir, "H3 (second start, the test)");
        var wal = WalBytes(dir, Store);
        var freeAfter = Scalar(watcher, "PRAGMA freelist_count;");
        Say($"H3: RESULT {second.Result}; freelist_count {free} -> {freeAfter}; the test took {second.Seconds:F2} s "
            + $"({(free > 0 ? second.Seconds / (free * 4096.0 / (100.0 * 1024 * 1024)) : 0):F2} s per 100 MB of free pages); WAL {wal} bytes when the start ended; "
            + $"db {bytesBefore} bytes before");
        var info = second.Lines.Where(l => l.Level == Serilog.Events.LogEventLevel.Information).ToList();
        Assert.Equal("AlreadyIncremental", second.Result);
        Assert.Equal(0L, freeAfter);
        Assert.Single(info);
        Assert.DoesNotContain(second.Lines, l => l.Level > Serilog.Events.LogEventLevel.Information);
        watcher.Close();
        SqliteConnection.ClearAllPools();
        Say($"H3: after the last connection closed: {Sizes(dir, Store)}");
    }

    [LiveFact(CopyVar)]
    public void H3b_the_cache_store_copy_passes_the_start_step()
    {
        const string cache = "SQLTriage-cache.db";
        var pristine = Arm("H3b");
        Assert.True(File.Exists(Path.Combine(pristine, cache)), $"no {cache} beside the governance copy");
        var dir = FreshCopy(pristine, "h3b", cache);
        long free, mode;
        using (var c = Open(dir, cache))
        {
            free = Scalar(c, "PRAGMA freelist_count;");
            mode = Scalar(c, "PRAGMA auto_vacuum;");
            Say($"H3b: before the start: auto_vacuum {mode}, freelist_count {free}, page_count {Scalar(c, "PRAGMA page_count;")}");
        }
        var start = Start(dir, "H3b", store: cache);
        using var after = Open(dir, cache);
        var freeAfter = Scalar(after, "PRAGMA freelist_count;");
        Say($"H3b: RESULT {start.Result}; freelist_count {free} -> {freeAfter}; auto_vacuum {Scalar(after, "PRAGMA auto_vacuum;")}; {start.Seconds:F2} s");
        Assert.Contains(start.Result, new[] { "AlreadyIncremental", "Repaired", "Converted" });
        Assert.Equal(0L, freeAfter);
        Assert.Equal(2L, Scalar(after, "PRAGMA auto_vacuum;"));
    }

    // ── D5: the process is killed during the rewrite ─────────────────────────────────────────────

    /// <summary>The child half of D5: runs the start step in ITS OWN process over the folder the parent made, writing its
    /// process id to <c>vacuum-started.txt</c> when the "Repairing" line is logged, and <c>child-finished.txt</c> if it
    /// is not killed first. Armed only by the parent (<c>SQLT_GHR_D5_DIR</c>).</summary>
    [LiveFact(CopyVar, D5DirVar)]
    public void D5_child_runs_the_start_step_in_a_process_to_be_killed()
    {
        Arm("D5-child");
        var dir = LiveFactAttribute.RequireArmed(D5DirVar);
        RefuseLivePath(dir);
        var (log, _) = NewLog(m =>
        {
            if (m.Contains("Repairing", StringComparison.Ordinal))
                File.WriteAllText(Path.Combine(dir, "vacuum-started.txt"), Environment.ProcessId.ToString());
        });
        var outcomes = SqliteCipherHelper.ConvertStoresAtStart(dir, log);
        var mine = outcomes.Single(o => o.Store == Store);
        File.WriteAllText(Path.Combine(dir, "child-finished.txt"), mine.Result.ToString());
        Say($"D5-child: not killed; result {mine.Result}");
    }

    [LiveFact(CopyVar)]
    public void D5_a_process_killed_during_the_rewrite_leaves_a_file_that_opens_with_every_row()
    {
        var pristine = Arm("D5");
        var killAfterMs = int.TryParse(Environment.GetEnvironmentVariable(D5KillAfterVar), out var k) ? k : 2000;
        var dir = FreshCopy(pristine, "d5");
        SortedDictionary<string, long> before;
        using (var c = Open(dir)) before = RowCounts(c);
        SqliteConnection.ClearAllPools();
        Say($"D5: row counts before: {Show(before)}; {Sizes(dir, Store)}");

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(typeof(StoreRepairAtStartLiveTests).Assembly.Location);
        psi.ArgumentList.Add("--filter");
        psi.ArgumentList.Add("FullyQualifiedName~" + nameof(D5_child_runs_the_start_step_in_a_process_to_be_killed));
        psi.Environment[D5DirVar] = dir;
        // The child runs under the one bounded helper (census ChildProcessBoundCensusTests) on its own task; this
        // thread watches for the marker and kills the child's TEST HOST by the process id the marker carries.
        var child = System.Threading.Tasks.Task.Run(() => BoundedProcess.Run(psi, TimeSpan.FromMinutes(10), "the D5 child test run"));

        var marker = Path.Combine(dir, "vacuum-started.txt");
        var finished = Path.Combine(dir, "child-finished.txt");
        var wait = Stopwatch.StartNew();
        while (!File.Exists(marker) && !File.Exists(finished) && !child.IsCompleted && wait.Elapsed < TimeSpan.FromMinutes(5))
            Thread.Sleep(100);
        Assert.True(File.Exists(marker), $"the child never logged the Repairing line (exited={child.IsCompleted}, finished={File.Exists(finished)}, waited {wait.Elapsed.TotalSeconds:F0} s)"
            + (child.IsCompleted ? Environment.NewLine + child.Result.Output : ""));
        Thread.Sleep(killAfterMs);
        var pidText = "";
        for (var i = 0; i < 20 && pidText.Length == 0; i++)
        {
            try { pidText = File.ReadAllText(marker).Trim(); } catch (IOException) { /* still being written */ }
            if (pidText.Length == 0) Thread.Sleep(50);
        }
        var pid = int.Parse(pidText);
        var finishedBeforeKill = File.Exists(finished);
        Say($"D5: {killAfterMs} ms after the child's Repairing line (test host pid {pid}); it had finished before the kill: {finishedBeforeKill}");
        // Before the kill: a child that has finished may have exited, and Process.GetProcessById then throws its own error.
        Assert.False(finishedBeforeKill, $"the rewrite ended before the kill at {killAfterMs} ms: set {D5KillAfterVar} lower");
        using (var host = Process.GetProcessById(pid))
        {
            host.Kill();
            host.WaitForExit(30000);
        }
        var run = child.Wait(TimeSpan.FromSeconds(90)) ? child.Result : null;
        Say($"D5: the child test run ended: {(run == null ? "not within 90 s of the kill" : $"finished={run.Finished} exit={run.ExitCode}")}");
        Say($"D5: killed the child test host (pid {pid}) {killAfterMs} ms after its Repairing line; after the kill: {Sizes(dir, Store)}");

        // The file opens with every row. It is either the original (fails the test) or the repaired file (passes it).
        string state;
        using (var c = Open(dir))
        {
            var counts = RowCounts(c);
            Say($"D5: row counts after the kill: {Show(counts)}");
            Assert.Equal(Show(before), Show(counts));
            var free = Scalar(c, "PRAGMA freelist_count;");
            if (free == 0) state = "REPAIRED (no free page: it passes the test)";
            else
            {
                var h = RunHelper(c);
                state = h.Threw && h.Code == 11
                    ? $"ORIGINAL (freelist_count {free}; the helper fails with error 11: it still fails the test)"
                    : $"UNEXPECTED (freelist_count {free}; helper threw={h.Threw} code={h.Code} returned={h.Returned})";
            }
            Say($"D5: the file after the kill is the {state}");
        }
        Assert.False(state.StartsWith("UNEXPECTED", StringComparison.Ordinal), state);

        // The next start: repairs the original, or finds the repaired file healthy.
        var next = Start(dir, "D5 (next start)");
        using var after = Open(dir);
        var countsAfter = RowCounts(after);
        Say($"D5: next start RESULT {next.Result}; freelist_count {Scalar(after, "PRAGMA freelist_count;")}; row counts: {Show(countsAfter)}");
        Assert.Equal(state.StartsWith("ORIGINAL", StringComparison.Ordinal) ? "Repaired" : "AlreadyIncremental", next.Result);
        Assert.Equal(0L, Scalar(after, "PRAGMA freelist_count;"));
        Assert.Equal(Show(before), Show(countsAfter));
    }
}
