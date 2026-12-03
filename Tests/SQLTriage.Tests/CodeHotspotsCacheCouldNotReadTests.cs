/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I2 / INV-H2 (lane bundle-code-hotspots-and-plan-viewer, member code-hotspots-cache-read-failure-shown-as-absent): a
/// failed read of the Code Hotspots cache store is never shown as absence. <c>CodeHotspotsCacheService.ReadCaptureTimes</c>
/// and <c>ReadHasDelta</c> return <see cref="HistoryRead{T}"/>, and the page's cadence line
/// (<c>CodeHotspots.CadenceLineText</c>) shows <see cref="HistoryRead.CouldNotReadText"/> on a failed read, never
/// "none is stored". The census of the read methods is <c>HistoryReadCensusTests</c>; this class proves the behaviour.
///
/// <para>Every fixture names its file <c>code-hotspots-cache.db</c> inside its own temp folder, so the real store
/// registry policy applies (EmptyOk: a key that does not open the file sets it aside and starts an empty store). The
/// corrupted fixture overwrites only the pages the snapshots took AFTER construction (never page 1 or the schema, which
/// the open probe reads), with <c>HistoryReadCouldNotReadTests.CorruptPages</c>.</para>
///
/// <para>The members the base build lacks (<c>ReadCaptureTimes</c>, <c>ReadHasDelta</c>, <c>CadenceLineText</c>) and
/// <c>Local</c> are reached through ONE reflection helper (<see cref="Call"/>), which fails the test when a member is
/// missing, so this class compiles against the base and runs there red.</para>
/// </summary>
public sealed class CodeHotspotsCacheCouldNotReadTests : IDisposable
{
    private const string StoreFile = "code-hotspots-cache.db";
    private const string PageTypeName = "SQLTriage.Pages.CodeHotspots";

    private readonly ITestOutputHelper _out;
    private readonly string _root;
    private readonly List<IDisposable> _owned = new();

    public CodeHotspotsCacheCouldNotReadTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(Path.GetTempPath(), "chcnr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _owned) try { d.Dispose(); } catch { /* test cleanup */ }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }

    // ── the one reflection helper ────────────────────────────────────────────────────────────────

    /// <summary>Calls <paramref name="member"/> on <paramref name="target"/> (an instance) or on the page type (static,
    /// when <paramref name="target"/> is null). Fails the test when the member is not there.</summary>
    private static object? Call(object? target, string member, params object[] args)
    {
        var type = target?.GetType() ?? typeof(CodeHotspotsService).Assembly.GetType(PageTypeName);
        if (type is null) Assert.Fail($"{PageTypeName} not found");
        var flags = BindingFlags.Public | BindingFlags.NonPublic | (target is null ? BindingFlags.Static : BindingFlags.Instance);
        var m = type!.GetMethods(flags).FirstOrDefault(x => x.Name == member && x.GetParameters().Length == args.Length);
        if (m is null) Assert.Fail($"{member} not found");
        return m!.Invoke(target, args);
    }

    private static (bool CouldNotRead, bool StoreRefused, object? Value) Verdict(object? r)
    {
        Assert.True(r is not null && r.GetType().GetProperty("CouldNotRead") is not null,
            $"expected a HistoryRead, got {r?.GetType().Name ?? "null"}");
        var t = r!.GetType();
        return ((bool)t.GetProperty("CouldNotRead")!.GetValue(r)!, (bool)t.GetProperty("StoreRefused")!.GetValue(r)!,
                t.GetProperty("Value")!.GetValue(r));
    }

    private static (string? Line, string SpanText) Cadence(HistoryRead<IReadOnlyList<DateTimeOffset>> times, TimeSpan interval)
    {
        var r = Call(null, "CadenceLineText", times, interval);
        if (r is not ValueTuple<string, string> vt)
        {
            Assert.Fail($"CadenceLineText returned {r?.GetType().Name ?? "null"}");
            return default;
        }
        return vt;
    }

    private static string Local(DateTimeOffset at) => (string)Call(null, "Local", at)!;

    // ── fixtures ─────────────────────────────────────────────────────────────────────────────────

    private string NewDir(string tag)
    {
        var d = Path.Combine(_root, tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private CodeHotspotsCacheService Cache(string dir)
    {
        var s = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, Path.Combine(dir, StoreFile));
        _owned.Add(s);
        return s;
    }

    /// <summary>The store's page count after a WAL checkpoint. Also used by CodeHotspotsDrawFailureRenderTests (G1).</summary>
    internal static long PageCount(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared");
        using (var cp = c.CreateCommand()) { cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; cp.ExecuteNonQuery(); }
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA page_count;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>One snapshot of <paramref name="rows"/> distinct statements, each with a 200-character snippet so the
    /// rows take many pages. Also used by CodeHotspotsDrawFailureRenderTests (G1).</summary>
    internal static CodeHotspotsCacheService.TestSnapshotRow[] Rows(int rows) =>
        Enumerable.Range(0, rows).Select(i => new CodeHotspotsCacheService.TestSnapshotRow(
            "0x" + i.ToString("X8", System.Globalization.CultureInfo.InvariantCulture), i * 10, i * 10 + 8, 5, "db", 100 + i,
            "dbo.p" + i, new string('s', 200), 10 + i, 1000 + i, 10, 0)).ToArray();

    private static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);

    // ── (a) a key that does not open the file: EmptyOk sets it aside, the store really is empty ──────

    [Fact]
    public void A_foreign_key_file_is_set_aside_and_reads_as_an_empty_store()
    {
        var dir = NewDir("foreign");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(Path.Combine(dir, StoreFile));
        var svc = Cache(dir);

        var times = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        var delta = Verdict(Call(svc, "ReadHasDelta", "SRV"));
        var asides = Directory.GetFiles(dir, StoreFile + ".pre-reinit-*");
        _out.WriteLine($"foreign key: times CouldNotRead={times.CouldNotRead}, delta CouldNotRead={delta.CouldNotRead}, asides {asides.Length}");

        Assert.True(asides.Length >= 1,
            "STOP (brief 3.2-5 a): the foreign-key cache file was not set aside; the EmptyOk re-initialise premise is refuted");
        Assert.False(times.CouldNotRead, "an EmptyOk re-initialised store is empty, not a failed read");
        Assert.Empty((IReadOnlyList<DateTimeOffset>)times.Value!);
        Assert.False(delta.CouldNotRead);
        Assert.False((bool)delta.Value!);
    }

    // ── (b) the snapshots' pages corrupted after construction: a failed read, never "none stored" ────

    [Fact]
    public void A_store_corrupted_in_the_snapshots_pages_reads_as_could_not_read()
    {
        var dir = NewDir("corrupt");
        var path = Path.Combine(dir, StoreFile);
        var svc = Cache(dir);
        var first = PageCount(path) + 1;
        svc.InsertTestSnapshot("SRV", T0.ToUnixTimeMilliseconds(), Rows(600));
        svc.InsertTestSnapshot("SRV", T0.AddHours(12).ToUnixTimeMilliseconds(), Rows(600));
        var last = PageCount(path);
        Assert.True(last >= first + 3, $"the snapshots took only {last - first + 1} pages");

        var healthyTimes = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        var healthyDelta = Verdict(Call(svc, "ReadHasDelta", "SRV"));
        Assert.False(healthyTimes.CouldNotRead, "the healthy filled store must read");
        Assert.Equal(2, ((IReadOnlyList<DateTimeOffset>)healthyTimes.Value!).Count);
        Assert.True((bool)healthyDelta.Value!);

        HistoryReadCouldNotReadTests.CorruptPages(path, first, last);
        var times = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        var delta = Verdict(Call(svc, "ReadHasDelta", "SRV"));
        var asides = Directory.GetFiles(dir, StoreFile + ".pre-reinit-*");
        _out.WriteLine($"pages {first}-{last} corrupted: times CouldNotRead={times.CouldNotRead} StoreRefused={times.StoreRefused}; "
            + $"delta CouldNotRead={delta.CouldNotRead} StoreRefused={delta.StoreRefused}; asides {asides.Length}");

        Assert.True(asides.Length == 0,
            "STOP (brief 3.2-5 b): the snapshots-page corruption re-initialised the store instead of failing the read");
        Assert.True(times.CouldNotRead, "ReadCaptureTimes: a corrupted store read as no snapshots (INV-H2)");
        Assert.False(times.StoreRefused, "ReadCaptureTimes: corruption is not the key's refusal");
        Assert.True(delta.CouldNotRead, "ReadHasDelta: a corrupted store read as no delta (INV-H2)");
        Assert.False(delta.StoreRefused, "ReadHasDelta: corruption is not the key's refusal");
    }

    // ── (c) a readable store: 0, 1, 2 snapshots ─────────────────────────────────────────────────

    [Fact]
    public void A_readable_store_reads_its_snapshots_newest_first()
    {
        var svc = Cache(NewDir("readable"));
        var zero = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        Assert.False(zero.CouldNotRead);
        Assert.Empty((IReadOnlyList<DateTimeOffset>)zero.Value!);
        Assert.False((bool)Verdict(Call(svc, "ReadHasDelta", "SRV")).Value!);

        svc.InsertTestSnapshot("SRV", T0.ToUnixTimeMilliseconds(), Rows(3));
        var one = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        Assert.False(one.CouldNotRead);
        Assert.Equal(new[] { T0 }, ((IReadOnlyList<DateTimeOffset>)one.Value!).ToArray());
        Assert.False((bool)Verdict(Call(svc, "ReadHasDelta", "SRV")).Value!);

        svc.InsertTestSnapshot("SRV", T0.AddHours(12).ToUnixTimeMilliseconds(), Rows(3));
        var two = Verdict(Call(svc, "ReadCaptureTimes", "SRV"));
        Assert.False(two.CouldNotRead);
        Assert.Equal(new[] { T0.AddHours(12), T0 }, ((IReadOnlyList<DateTimeOffset>)two.Value!).ToArray());
        var delta = Verdict(Call(svc, "ReadHasDelta", "SRV"));
        Assert.False(delta.CouldNotRead);
        Assert.True((bool)delta.Value!);
    }

    // ── (d) the page's cadence line ─────────────────────────────────────────────────────────────

    private static readonly TimeSpan Interval = TimeSpan.FromHours(12);
    private static string Every => $"Captured every {AlertCadence.FormatDuration(Interval)} (CodeHotspots:CaptureIntervalMinutes).";

    [Fact]
    public void The_cadence_line_shows_could_not_read_on_a_failed_read()
    {
        var failed = HistoryRead.Failed<IReadOnlyList<DateTimeOffset>>(Array.Empty<DateTimeOffset>(), new InvalidOperationException("x"));
        var (line, span) = Cadence(failed, Interval);
        _out.WriteLine(line);
        Assert.Contains(HistoryRead.CouldNotReadText, line);
        Assert.DoesNotContain("none is stored", line);
        Assert.Equal($"{HistoryRead.CouldNotReadText} {Every}", line);
        Assert.Equal("", span);
    }

    [Fact]
    public void The_cadence_line_keeps_the_three_read_wordings()
    {
        var none = Cadence(HistoryRead.Read<IReadOnlyList<DateTimeOffset>>(Array.Empty<DateTimeOffset>()), Interval);
        Assert.Equal($"Delta needs two snapshots; none is stored for this server yet. {Every}", none.Line);
        Assert.Equal("", none.SpanText);

        var one = Cadence(HistoryRead.Read<IReadOnlyList<DateTimeOffset>>(new[] { T0 }), Interval);
        Assert.Equal($"Delta needs two snapshots; the next is due about {Local(T0 + Interval)}. "
            + $"Cumulative shows the plan cache now. {Every}", one.Line);
        Assert.Equal("", one.SpanText);

        var newer = T0.AddHours(12);
        var two = Cadence(HistoryRead.Read<IReadOnlyList<DateTimeOffset>>(new[] { newer, T0 }), Interval);
        var spanText = AlertCadence.FormatDuration(newer - T0);
        Assert.Equal($"Delta covers {spanText}, from {Local(T0)} to {Local(newer)}. {Every} "
            + "Delta leaves out plans evicted between the two snapshots.", two.Line);
        Assert.Equal($" ({spanText})", two.SpanText);
    }
}
